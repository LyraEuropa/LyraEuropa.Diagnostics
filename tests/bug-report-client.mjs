// SPDX-License-Identifier: EUPL-1.2
// Runs the browser module as it ships (src/LyraEuropa.Diagnostics.Core/wwwroot/lyra-bug-report.js, copied unchanged
// into a temporary folder beside a stand-in of the page rasterizer, which needs a real page) with the few browser
// objects it reads, and Node.js's own fetch against a real local HTTP server:
// - submit() announces a stored report only when the server answers with its id: a redirect to a sign-in page (what
//   cookie authentication does for a signed-out user) is not followed and reads as 401, a 200 HTML page is a failure,
//   a 401 stays a 401;
// - a screenshot the server refuses as too large (413) is dropped and the report sent again without it, once;
// - collectState() redacts the keys of a host state (a cache keyed by address or by token) and keeps them apart.
// No dependency: Node.js 18 or later. CI runs it.
//
//   node tests/bug-report-client.mjs
//
// Prints one line per failure and a summary line; exits with 1 when a check fails.

import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const folder = mkdtempSync(join(tmpdir(), 'lyra-bug-report-'));
copyFileSync(join(root, 'src/LyraEuropa.Diagnostics.Core/wwwroot/lyra-bug-report.js'), join(folder, 'lyra-bug-report.mjs'));
mkdirSync(join(folder, 'lib/modern-screenshot'), { recursive: true });
// The rasterizer's stand-in: a PNG signature and a few bytes, as domToBlob returns a PNG of the page.
writeFileSync(join(folder, 'lib/modern-screenshot/modern-screenshot.mjs'),
    'export async function domToBlob() { return new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3])], { type: "image/png" }); }\n');

// The browser objects the module reads.
const listeners = () => ({ addEventListener() {}, removeEventListener() {} });
Object.assign(globalThis, listeners(), {
    window: globalThis,
    location: { href: 'https://app.test/page?token=SECRETURL' },
    history: { pushState() {}, replaceState() {} },
    document: {
        title: 'Page', referrer: '', visibilityState: 'visible',
        documentElement: { clientWidth: 800, clientHeight: 600 },
        getElementById: () => null, querySelector: () => null,
    },
    screen: { width: 1920, height: 1080 },
    devicePixelRatio: 1, innerWidth: 800, innerHeight: 600, scrollX: 0, scrollY: 0,
    matchMedia: () => ({ matches: false }),
    getComputedStyle: () => ({ display: 'none' }),
    requestAnimationFrame: callback => setTimeout(callback, 0),
    Element: class Element {},
});
Object.defineProperty(globalThis, 'navigator', { value: { userAgent: 'node', language: 'en', languages: ['en'], onLine: true }, configurable: true });

// The server: each path answers as a host can.
const received = [];
const server = createServer((request, response) => {
    const chunks = [];
    request.on('data', chunk => chunks.push(chunk));
    request.on('end', () => {
        const body = Buffer.concat(chunks).toString('latin1');
        received.push({ method: request.method, path: request.url, screenshot: body.includes('name="screenshot"'), marker: request.headers['x-lyra-bug-report'] });
        const json = (status, value) => {
            response.writeHead(status, { 'content-type': 'application/json; charset=utf-8' });
            response.end(JSON.stringify(value));
        };
        switch (request.url) {
            case '/redirect':
                response.writeHead(302, { location: '/signin?ReturnUrl=%2Fredirect' });
                return response.end();
            case '/signin?ReturnUrl=%2Fredirect':
            case '/html':
                response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
                return response.end('<!DOCTYPE html><title>Sign in</title>');
            case '/unauthorized':
                response.writeHead(401);
                return response.end();
            case '/too-large':
                return received.at(-1).screenshot ? json(413, {}) : json(201, { id: 'r-2' });
            case '/created':
                return json(201, { id: 'r-1' });
            default:
                response.writeHead(404);
                return response.end();
        }
    });
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;

let failed = 0;
let checks = 0;
const check = (condition, message) => {
    checks++;
    if (!condition) {
        failed++;
        console.log(`FAIL ${message}`);
    }
};

try {
    const module = await import(pathToFileURL(join(folder, 'lyra-bug-report.mjs')).href);
    module.install();
    const draft = includeScreenshot => ({ reportId: crypto.randomUUID(), description: 'It broke', voiceTranscript: null, includeScreenshot });
    const submit = async (path, includeScreenshot = false) => {
        received.length = 0;
        const shot = await module.capture('d1', null);
        check(shot.ok, `capture() failed: ${shot.error}`);
        const result = await module.submit(`${base}${path}`, 'd1', draft(includeScreenshot));
        return { result, requests: [...received] };
    };

    let { result, requests } = await submit('/redirect');
    check(result.status === 401 && result.id === null, `a redirect to the sign-in page reads as 401 without id: ${JSON.stringify(result)}`);
    check(requests.length === 1 && requests[0].method === 'POST', `the redirect is not followed: ${JSON.stringify(requests)}`);

    ({ result, requests } = await submit('/html'));
    check(result.status === 200 && result.id === null && /no report id/.test(result.error ?? ''), `a 200 HTML page is not a stored report: ${JSON.stringify(result)}`);

    ({ result } = await submit('/unauthorized'));
    check(result.status === 401 && result.id === null && result.error === 'HTTP 401', `a 401 stays a 401: ${JSON.stringify(result)}`);

    ({ result, requests } = await submit('/too-large', true));
    check(result.status === 201 && result.id === 'r-2' && result.screenshotDropped === true, `a 413 sends the report again without the screenshot: ${JSON.stringify(result)}`);
    check(requests.length === 2 && requests[0].screenshot && !requests[1].screenshot && requests.every(r => r.marker === '1'),
        `the first request carries the screenshot, the second not: ${JSON.stringify(requests)}`);

    ({ result, requests } = await submit('/created', true));
    check(result.status === 201 && result.id === 'r-1' && result.screenshotDropped === false, `a stored report has its id: ${JSON.stringify(result)}`);
    check(requests.length === 1 && requests[0].screenshot, `the screenshot goes with the report: ${JSON.stringify(requests)}`);

    // A host state keyed by address or by token: the keys lose their secrets and stay apart.
    window.LyraBugReport.registerState('cache', () => ({
        'https://api.x.com/v1?access_token=SECRET6': 'ok',
        'Bearer TOPAZ7abcdef': 1,
        'Bearer OTHER8abcdef': 2,
        'Bearer [redacted] (2)': 3,
        nested: { 'Bearer RUBY9abcdef': 'Bearer JADE0abcdef' },
    }));
    const state = await module.collectState();
    const cache = state.app.cache;
    const keys = Object.keys(cache);
    const expected = ['https://api.x.com/v1?access_token=[redacted]', 'Bearer [redacted]', 'Bearer [redacted] (2)', 'Bearer [redacted] (2) (2)', 'nested'];
    check(JSON.stringify(keys) === JSON.stringify(expected), `the state's keys are redacted and unique: ${JSON.stringify(keys)}`);
    check(cache['Bearer [redacted] (2)'] === 2, `the values follow their keys: ${JSON.stringify(cache)}`);
    const serialized = JSON.stringify(state);
    for (const secret of ['SECRET6', 'TOPAZ7', 'OTHER8', 'RUBY9', 'JADE0', 'SECRETURL'])
        check(!serialized.includes(secret), `the state keeps ${secret}`);
} catch (error) {
    failed++;
    console.log(`FAIL ${error?.stack ?? error}`);
} finally {
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    rmSync(folder, { recursive: true, force: true });
}

console.log(`Browser client: ${checks} checks, ${failed} failure(s).`);
// The exit code, not process.exit(): the event loop ends on its own once the server is closed.
process.exitCode = failed === 0 ? 0 : 1;
