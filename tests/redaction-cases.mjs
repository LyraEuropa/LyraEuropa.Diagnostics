// SPDX-License-Identifier: EUPL-1.2
// Runs the browser's redaction as it ships (the "redaction" region of src/LyraEuropa.Diagnostics.Core/wwwroot/
// lyra-bug-report.js, evaluated alone: the rest of the module needs a browser) against:
// - the shared cases (tests/LyraEuropa.Diagnostics.Tests/redaction-cases.json), the same cases the .NET tests run
//   through the server's rules;
// - the large texts (tests/LyraEuropa.Diagnostics.Tests/redaction-large-texts.json), the same shapes the .NET tests
//   time on the server: each must be cut in well under a second, and redact() must stay linear on it (best of three
//   runs of each measure);
// - a second redaction of each expected result, which must change nothing (the server redacts again);
// - the case-insensitive matching: no character outside ASCII may match an ASCII letter, except the Kelvin sign, which
//   redact() reads as a K as .NET does.
// No dependency: Node.js 18 or later. CI runs it.
//
//   node tests/redaction-cases.mjs
//
// Prints one line per failure and a summary line; exits with 1 when a check fails or the script cannot be read.

import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import v8 from 'node:v8';
import vm from 'node:vm';

const LIMIT_MS = 500;
const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const script = readFileSync(join(root, 'src/LyraEuropa.Diagnostics.Core/wwwroot/lyra-bug-report.js'), 'utf8');
// The files write the header and footer lines of their made-up private keys as <<BEGIN ...>> and <<END ...>>, so that no
// secret scanner takes a sample for a key: the dashes come back here, as RedactionSamples.cs does for the .NET tests.
const read = name => JSON.parse(readFileSync(join(root, 'tests/LyraEuropa.Diagnostics.Tests', name), 'utf8')
    .replace(/<<((?:BEGIN|END) [A-Z ]*)>>/g, '-----$1-----'));
const cases = read('redaction-cases.json');
const largeTexts = read('redaction-large-texts.json');

const region = script.match(/^\/\/ #region redaction[^\n]*\n([\s\S]*?)^\/\/ #endregion redaction$/m);
if (!region) {
    console.error('The browser script has no redaction region.');
    process.exit(1);
}

const context = vm.createContext({});
vm.runInContext(`${region[1]}\nglobalThis.redact = redact; globalThis.cut = cut; globalThis.limits = { MAX_TEXT, MAX_SCAN };`, context);

let failed = 0;
const fail = message => {
    failed++;
    console.log(`FAIL ${message}`);
};

for (const { text, expected } of cases) {
    const actual = context.redact(text);
    if (actual !== expected)
        fail(`${JSON.stringify(text)}\n  expected ${JSON.stringify(expected)}\n  actual   ${JSON.stringify(actual)}`);
    // The server redacts again what the browser already redacted: the second pass must change nothing.
    const again = context.redact(expected);
    if (again !== expected) fail(`redacting twice changes ${JSON.stringify(expected)} into ${JSON.stringify(again)}`);
}

// The large texts are expanded as LargeText in BugReportRedactionTimingTests.cs: the prefix, then the unit repeated
// (until the text reaches the shape's length, or a given number of times).
const expand = ({ prefix, unit, length }) => (prefix + unit.repeat(Math.ceil(length / unit.length))).slice(0, length);
const repeat = ({ prefix, unit }, count) => prefix + unit.repeat(count);
// A garbage collection before each timed run, so that none falls inside a measure (the flag is set before the first
// collection function is created).
v8.setFlagsFromString('--expose-gc');
const collect = vm.runInNewContext('gc');
const time = (run, text) => {
    collect();
    const started = performance.now();
    const result = run(text);
    return { result, ms: performance.now() - started };
};
// The best of three runs: a pause of the machine lengthens one run, a quadratic rule every run.
const best = (run, text, runs = 3) => {
    let fastest = { result: '', ms: Infinity };
    for (let attempt = 0; attempt < runs; attempt++) {
        const measure = time(run, text);
        if (measure.ms < fastest.ms) fastest = measure;
    }
    return fastest;
};
// What the measures are, so the ceiling keeps its margin under load: cut() is what the page runs on a captured text
// (it reads at most MAX_SCAN characters), timed on the whole 1.27 million characters; redact() itself is checked for
// linearity, on about 128 Ki then four times as many characters (whole units, so no secret is cut in two), after a
// warm-up run (V8 compiles a regular expression after its first runs), the two lengths measured in turn five times and
// the fastest of each kept, so that a load of the machine weighs on both: a text four times as long may take at most
// ten times as long (a linear rule measures 4 to 7 times, the caches filling up; a quadratic one 16 times), plus a few
// milliseconds of timer noise. A first measure already past the ceiling fails without the others.
const LINEAR_CHARACTERS = 128 * 1024;
const LINEAR_SCALE = 4;
const LINEAR_FACTOR = 10;
const LINEAR_ROUNDS = 5;
const NOISE_MS = 5;
const LINEAR_ATTEMPTS = 3;
const isLinear = (single, long) => long.ms <= LINEAR_FACTOR * single.ms + NOISE_MS && long.ms <= LIMIT_MS;
const timings = [];
for (const shape of largeTexts) {
    const cutRun = best(context.cut, expand(shape));
    timings.push(`${shape.name}/cut ${cutRun.ms.toFixed(1)} ms`);
    if (cutRun.ms > LIMIT_MS) fail(`${shape.name}: cut() took ${cutRun.ms.toFixed(0)} ms on ${shape.length} characters (limit ${LIMIT_MS} ms)`);
    if (cutRun.result.length > context.limits.MAX_TEXT + 1) fail(`${shape.name}: cut() returned ${cutRun.result.length} characters`);
    const units = Math.ceil(LINEAR_CHARACTERS / shape.unit.length);
    const singleText = repeat(shape, units);
    const longText = repeat(shape, LINEAR_SCALE * units);
    let single = time(context.redact, singleText);
    if (single.ms > LIMIT_MS) {
        fail(`${shape.name}: redact() took ${single.ms.toFixed(0)} ms on ${singleText.length} characters (limit ${LIMIT_MS} ms)`);
        continue;
    }
    context.redact(longText);
    // A measure that fails is taken again, up to three times: a load of the machine passes, a quadratic rule fails the
    // three.
    let long = { result: '', ms: Infinity };
    for (let attempt = 0; attempt < LINEAR_ATTEMPTS && (attempt === 0 || !isLinear(single, long)); attempt++) {
        for (let round = 0; round < LINEAR_ROUNDS; round++) {
            const one = time(context.redact, singleText);
            const two = time(context.redact, longText);
            if (one.ms < single.ms) single = one;
            if (two.ms < long.ms) long = two;
        }
    }
    timings.push(`${shape.name}/redact ${single.ms.toFixed(1)} ms, ${LINEAR_SCALE} times the text ${long.ms.toFixed(1)} ms`);
    if (!isLinear(single, long))
        fail(`${shape.name}: redact() is not linear: ${single.ms.toFixed(1)} ms, then ${long.ms.toFixed(1)} ms on ${LINEAR_SCALE} times the text`);
    for (const [name, result] of [['cut', cutRun.result], ['redact', long.result]]) {
        for (const secret of shape.secrets) {
            if (result.includes(secret)) fail(`${shape.name}: ${name}() kept ${JSON.stringify(secret)}`);
        }
    }
}

// A long text with no space (a logged JSON object) keeps its start: only its last value goes at the cut.
const json = JSON.stringify({ items: Array.from({ length: 5000 }, (_, id) => ({ id, name: `item${id}` })) });
const cutJson = context.cut(json);
if (!cutJson.startsWith('{"items":[{"id":0,"name":"item0"}') || cutJson.length !== context.limits.MAX_TEXT + 1)
    fail(`a long JSON text lost its start: ${JSON.stringify(cutJson.slice(0, 80))} (${cutJson.length} characters)`);
// A token cut in two by MAX_SCAN, after an image the redaction shrinks, would show its start: its last word goes.
const image = 'data:image/png;base64,';
const cutToken = context.cut(image + 'A'.repeat(context.limits.MAX_SCAN - 12 - image.length) + ' Bearer abcdefghijklmnopqrstuvwxyz');
if (cutToken !== `${image}[redacted] Bearer …`) fail(`a token cut in two by MAX_SCAN: ${JSON.stringify(cutToken)}`);

const ascii = vm.runInContext('/^[A-Za-z]$/i', context);
const equated = [];
for (let code = 0x80; code <= 0xffff; code++) {
    if (ascii.test(String.fromCharCode(code))) equated.push(code.toString(16));
}
if (equated.length > 0) fail(`characters outside ASCII matching an ASCII letter: ${equated.join(', ')}`);
if (context.redact('to\u212Aen=abc') !== 'to\u212Aen=[redacted]') fail('the Kelvin sign is not read as a K');

console.log(timings.join('\n'));
console.log(`Browser redaction: ${cases.length} cases, ${largeTexts.length} large texts, ${failed} failure(s).`);
process.exit(failed === 0 ? 0 : 1);
