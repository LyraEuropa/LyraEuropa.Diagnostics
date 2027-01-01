// SPDX-License-Identifier: EUPL-1.2
// Watches a user's page through a slow link, as an assistant does: the sample application over HTTPS, a real Chromium
// browser, and between the two a relay that lets 5 KB pass each second, on the TCP connections themselves. Under HTTP/2 the
// browser has only one of these for the page, the stream of events and every question, so whatever the server writes ahead delays
// all the rest. The emulated networks of the browser would not show it.
//
// An assistant who signs out or loses the right, and one whose user stops, must be told and no longer see the page within 20
// seconds, and see no page afterwards, also one that was on its way. When nobody leaves, a page of 400 KB arrives, in one go.
// When the link dies, the page is put away.
//
//   dotnet build samples/LyraEuropa.Diagnostics.Sample.Web --configuration Release
//   node tests/remote-assistance-link.mjs samples/LyraEuropa.Diagnostics.Sample.Web/bin/Release/net11.0 [all]
//
// The folder may also be the one where the sample was published.
//
// Runs the two cases that failed before pages were sent in parts, over HTTP/2, in less than a minute; with "all", every case
// over HTTP/2 then HTTP/1.1, in about twenty minutes. Prints one line per case with what was measured, one per failure, and a
// summary line; exits with 1 when a check fails. No dependency: Node.js 18 or later, .NET and Chrome, Edge or Chromium
// (chromium.mjs).

import { spawn } from 'node:child_process';
import { createHash, createSign, generateKeyPairSync } from 'node:crypto';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { Agent, request as httpsRequest } from 'node:https';
import { connect, createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join, resolve as resolvePath } from 'node:path';
import { openBrowser } from './chromium.mjs';
import { createChecks, pause, until } from './remote-assistance-site.mjs';

const [folder, extent] = process.argv.slice(2);
if (!folder) {
    console.error('Usage: node tests/remote-assistance-link.mjs <folder of the built sample> [all]');
    process.exit(1);
}
const { check, finish } = createChecks('Remote assistance over a slow link');
const RATE = 5000; // bytes per second
const BUFFER = 300000; // bytes
const TOLD_WITHIN = 20000;
const work = mkdtempSync(join(tmpdir(), 'lyra-link-'));
process.once('exit', () => rmSync(work, { recursive: true, force: true }));

// ---- a certificate for localhost, made here: none is kept in the repository nor asked from the computer ----
function createCertificate() {
    const der = (tag, ...contents) => {
        const content = Buffer.concat(contents.map(part => Buffer.from(part)));
        const size = content.length < 128 ? [content.length] : content.length < 256 ? [0x81, content.length] : [0x82, content.length >> 8, content.length & 255];
        return Buffer.concat([Buffer.from([tag, ...size]), content]);
    };
    const sequence = (...contents) => der(0x30, ...contents);
    const time = days => der(0x17, `${new Date(Date.now() + days * 86400000).toISOString().replace(/[-:T]/g, '').slice(2, 14)}Z`);
    const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
    const signedWith = sequence(der(0x06, [0x2a, 0x86, 0x48, 0xce, 0x3d, 0x04, 0x03, 0x02])); // ECDSA with SHA-256
    const name = sequence(der(0x31, sequence(der(0x06, [0x55, 0x04, 0x03]), der(0x0c, 'localhost'))));
    const names = sequence(der(0x82, 'localhost'), der(0x82, '*.localhost'));
    const content = sequence(der(0xa0, der(0x02, [2])), der(0x02, [1]), signedWith, name, sequence(time(-1), time(2)), name,
        publicKey.export({ type: 'spki', format: 'der' }), der(0xa3, sequence(sequence(der(0x06, [0x55, 0x1d, 0x11]), der(0x04, names)))));
    const certificate = sequence(content, signedWith, der(0x03, [0], createSign('SHA256').update(content).sign(privateKey)));
    return {
        certificate: `-----BEGIN CERTIFICATE-----\n${certificate.toString('base64').replace(/(.{64})/g, '$1\n')}\n-----END CERTIFICATE-----\n`,
        key: privateKey.export({ type: 'pkcs8', format: 'pem' }),
        print: createHash('sha256').update(publicKey.export({ type: 'spki', format: 'der' })).digest('base64'),
    };
}
const { certificate, key, print } = createCertificate();
writeFileSync(join(work, 'certificate.pem'), certificate);
writeFileSync(join(work, 'key.pem'), key, { mode: 0o600 });

// ---- the application ----
async function startSample(protocols) {
    const child = spawn('dotnet', [join(resolvePath(folder), 'LyraEuropa.Diagnostics.Sample.Web.dll')], {
        cwd: resolvePath(folder),
        env: {
            ...process.env, ASPNETCORE_URLS: 'https://127.0.0.1:0', ASPNETCORE_ENVIRONMENT: 'Production', Kestrel__EndpointDefaults__Protocols: protocols,
            Kestrel__Certificates__Default__Path: join(work, 'certificate.pem'), Kestrel__Certificates__Default__KeyPath: join(work, 'key.pem'),
        },
        stdio: ['ignore', 'pipe', 'pipe'],
    });
    const stop = () => {
        process.off('exit', stop);
        child.kill();
    };
    process.once('exit', stop);
    let output = '';
    child.stdout.on('data', data => { output += data; });
    child.stderr.on('data', data => { output += data; });
    if (!await until(() => /listening on: https:\/\/127\.0\.0\.1:\d+/.test(output), 60000)) {
        throw new Error(`The sample did not start.\n${output}`);
    }
    return { port: Number(/listening on: https:\/\/127\.0\.0\.1:(\d+)/.exec(output)[1]), stop };
}

// ---- the link ----
// What the server sends waits for its turn on it, whatever connection it takes. As a proxy, a modem or the
// system itself does, it takes more than it lets through: up to BUFFER bytes of each connection wait there, and the server
// cannot take them back.
async function createLink(port) {
    const link = { rate: Infinity, dead: false, connections: 0 };
    let free = 0;
    const sockets = new Set();
    const server = createServer(browserSide => {
        const serverSide = connect(port, '127.0.0.1');
        link.connections++;
        for (const [from, to] of [[browserSide, serverSide], [serverSide, browserSide]]) {
            sockets.add(from);
            from.setNoDelay(true);
            from.on('error', () => to.destroy());
            from.on('close', () => { sockets.delete(from); to.destroy(); });
        }
        browserSide.on('data', data => link.dead || serverSide.write(data));
        let held = 0;
        let before = Promise.resolve();
        const pass = async data => {
            for (let start = 0; start < data.length && !browserSide.destroyed && !link.dead; start += 500) {
                const slice = data.subarray(start, start + 500);
                free = Math.max(free, Date.now()) + slice.length / link.rate * 1000;
                if (free > Date.now()) {
                    await pause(free - Date.now());
                }
                browserSide.write(slice);
                held -= slice.length;
                if (held < BUFFER) {
                    serverSide.resume();
                }
            }
        };
        serverSide.on('data', data => {
            held += data.length;
            if (held >= BUFFER) {
                serverSide.pause();
            }
            before = before.then(() => pass(data));
        });
    });
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    link.port = server.address().port;
    link.close = () => {
        sockets.forEach(socket => socket.destroy());
        server.close();
    };
    return link;
}

// ---- the user ---- their browser does nothing slow here: what it asks for is asked from this process
async function createUser(port) {
    const agent = new Agent({ keepAlive: true, ca: certificate, servername: 'localhost' });
    const cookies = new Map();
    const send = (method, path, body = '', headers = {}) => new Promise((resolve, reject) => {
        const request = httpsRequest({ host: '127.0.0.1', port, path, method, agent, headers: {
            ...headers, 'Content-Length': Buffer.byteLength(body), Cookie: [...cookies].map(pair => pair.join('=')).join('; '), 'X-Lyra-Remote-Assistance': '1',
        } }, response => {
            for (const cookie of response.headers['set-cookie'] ?? []) {
                const [, name, value] = /^([^=]+)=([^;]*)/.exec(cookie);
                cookies.set(name, value);
            }
            let text = '';
            response.setEncoding('utf8').on('data', data => { text += data; }).on('end', () => resolve({ status: response.statusCode, text }));
        });
        request.on('error', reject);
        request.end(body);
    });
    const [, field, token] = /name="([^"]+)" value="([^"]+)"/.exec((await send('GET', '/signin')).text);
    await send('POST', '/signin', new URLSearchParams({ [field]: token, role: 'User' }).toString(), { 'Content-Type': 'application/x-www-form-urlencoded' });
    const { sessionId, code } = JSON.parse((await send('POST', '/remote-assistance/codes')).text);
    const session = `/remote-assistance/sessions/${sessionId}`;
    let stopped = false;
    return {
        code,
        get stopped() { return stopped; },
        // Shows a page of that size, which says its number.
        show: async (number, size) => (await send('POST', `${session}/snapshot`, JSON.stringify({
            url: 'https://app.example/', title: `Page ${number}`, width: 800, height: 600, nodes: [{ p: -1, t: 'body', a: {} }, { p: 0, x: `number ${number}. ${'x'.repeat(size)}` }],
        }), { 'Content-Type': 'application/json' })).status,
        present: () => send('POST', `${session}/present`),
        async stop() {
            const at = Date.now();
            stopped = true;
            await send('POST', `${session}/stop`);
            return at;
        },
        close: () => agent.destroy(),
    };
}

// ---- what the user sends while the assistant watches ----
// Every send is counted, with why it failed. One failure is explained: the server no longer knows the session (404) once the
// user stopped. The user's requests do not take the slow link, and an assistant who leaves does not end the session.
function createSends(user) {
    const sends = {
        pages: 0, // accepted
        refused: 0, // after the user stopped
        failures: [],
        pending: new Set(),
        add(what, answer, page) {
            const counted = answer.then(status => {
                if (status === 204) {
                    sends.pages += page ? 1 : 0;
                } else if (status === 404 && user.stopped) {
                    sends.refused++;
                } else {
                    sends.failures.push(`${what}: status ${status}`);
                }
            }, error => {
                sends.failures.push(`${what}: ${error.message}`);
            }).then(() => { sends.pending.delete(counted); });
            sends.pending.add(counted);
            return counted;
        },
    };
    return sends;
}

// ---- the assistant ----
// Every change of what they see: when, the number of the page on screen (0 for none) and which text the page says.
const WATCH = `{
    window.seen = [];
    const frame = document.getElementById('lyra-ra-frame');
    const status = document.getElementById('lyra-ra-status');
    const texts = Object.entries(document.body.dataset).filter(([name]) => name.startsWith('text')).map(([name, text]) => [name, text.split('{')[0]]);
    const look = () => {
        const page = frame.checkVisibility() ? Number(/number (\\d+)\\./.exec(frame.srcdoc)?.[1] ?? 0) : 0;
        const says = texts.find(([, text]) => status.textContent.startsWith(text))?.[0] ?? '';
        if (seen.at(-1)?.page !== page || seen.at(-1)?.says !== says) seen.push({ at: Date.now(), page, says });
    };
    new MutationObserver(look).observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true });
    look();
}`;
const press = selector => `document.querySelector('${selector}').click()`;

async function createAssistant(browser, host, link, port, code) {
    const open = async (address, ready) => {
        const tab = await browser.newTab({ apart: true });
        await tab.open(address);
        await until(() => tab.run(ready), 20000);
        return tab;
    };
    // Signs in, out or as somebody else, in another tab and beside the slow link: a cookie belongs to a host, whatever its port.
    const direct = `https://${host}:${port}`;
    const signIn = async role => {
        const tab = await open(`${direct}/signin`, `!!document.querySelector('button')`);
        const at = Date.now();
        await tab.run(press(`button[value="${role}"]`));
        await until(async () => await tab.run('location.pathname') === '/', 20000);
        await tab.close();
        return at;
    };
    await signIn('Admin');
    const tab = await open(`https://${host}:${link.port}/remote-assistance/view`, `!!document.getElementById('lyra-ra-form')`);
    await tab.run(`${WATCH} document.getElementById('lyra-ra-code').value = '${code}'; ${press('#lyra-ra-form button')}`);
    return {
        seen: () => tab.run('seen'),
        now: async () => (await tab.run('seen')).at(-1),
        requests: () => tab.run(`performance.getEntriesByType('resource').filter(({ name }) => name.includes('/sessions/')).map(({ name, nextHopProtocol }) => ({ name, protocol: nextHopProtocol }))`),
        loseTheRight: () => signIn('User'),
        async signOut() {
            const other = await open(`${direct}/signin`, `!!document.querySelector('button')`);
            const at = Date.now();
            await other.run(`fetch('/signout', { method: 'POST' }).then(response => response.status)`);
            await other.close();
            return at;
        },
        close: () => tab.close(),
    };
}

// ---- the cases ----
// Each gives the moment it was done.
const LEAVES = {
    'signed out': { act: ({ assistant }) => assistant.signOut(), says: 'textNoAccess' },
    'right removed': { act: ({ assistant }) => assistant.loseTheRight(), says: 'textNoAccess' },
    'stopped by the user': { act: ({ user }) => user.stop(), says: 'textEnded' },
    'the link dies': { act: async ({ link }) => { link.dead = true; return Date.now(); }, says: 'textDisconnected' },
};
// Pages of 20 KB that change every second: they came one behind the other, before.
const CHANGING = { name: 'pages that change', size: 20000, period: 1000 };
// A page of 400 KB on its way while the one before is on screen.
const LARGE = { name: 'during a page of 400 KB', size: 400000 };

// The assistant stays: the page arrives, each of its parts asked for once, and the one before is there until then.
async function stay(name, { assistant, from }) {
    const there = await until(async () => (await assistant.now()).page === 2, 300000);
    const seconds = ((Date.now() - from) / 1000).toFixed(1);
    const parts = (await assistant.requests()).map(request => new URL(request.name).searchParams).filter(query => query.get('number') === '2').map(query => Number(query.get('from')));
    const seen = (await assistant.seen()).filter(({ at }) => at > from);
    console.log(`${name}: there after ${seconds} s, in ${parts.length} parts`);
    check(`${name}: it arrives`, there);
    check(`${name}: no part is asked for twice`, parts.length > 3 && parts.every((start, index) => index === 0 || start > parts[index - 1]));
    check(`${name}: the page before stays meanwhile, and nothing is said`, seen.every(({ page, says }) => page > 0 && says === 'textWatching'));
}

async function leave(name, leaves, watchedFor, { assistant, ...others }) {
    await pause(15000);
    const before = (await assistant.now()).page;
    const left = await leaves.act({ assistant, ...others });
    await until(async () => {
        const { page, says } = await assistant.now();
        return !page && says !== 'textWatching' && says !== 'textWaiting';
    }, 120000);
    const told = await assistant.now();
    await pause(watchedFor);
    const seen = (await assistant.seen()).filter(({ at }) => at > left);
    const meanwhile = seen.filter(({ at, page }) => at < told.at && page);
    const afterwards = seen.filter(({ at, page }) => at > told.at && page).length;
    const seconds = (told.at - left) / 1000;
    console.log(`${name}: page ${before} on screen, put away and told (${told.says}) after ${seconds.toFixed(1)} s, other pages shown meanwhile: ${meanwhile.length}, afterwards: ${afterwards}`);
    check(`${name}: a page is on screen until then`, before > 0);
    check(`${name}: put away and told within ${TOLD_WITHIN / 1000} s`, !told.page && seconds * 1000 <= TOLD_WITHIN);
    // An answer that left before may still be on its way for an instant, never a page.
    check(`${name}: no other page from the next second on`, afterwards === 0 && meanwhile.every(({ at }) => at < left + 1000));
    check(`${name}: told why`, (await assistant.now()).says === leaves.says);
}

let cases = 0;
async function run(browser, protocol, pages, reason, watchedFor) {
    const name = `${protocol}, ${pages.name}, ${reason ?? 'nobody leaves'}`;
    const host = `case${++cases}.localhost`;
    const sample = await startSample(protocol === 'h2' ? 'Http1AndHttp2' : 'Http1');
    const link = await createLink(sample.port);
    let user = null;
    let sending = null;
    try {
        user = await createUser(sample.port);
        const assistant = await createAssistant(browser, host, link, sample.port, user.code);
        let number = 1;
        await until(async () => await user.show(number, 1000) === 204);
        check(`${name}: a page is seen before`, await until(async () => (await assistant.now()).page === 1, 20000));
        link.rate = RATE;
        link.connections = 0;
        const sends = createSends(user);
        const show = () => {
            const shown = ++number;
            return sends.add(`page ${shown}`, user.show(shown, pages.size), true);
        };
        await show();
        const from = Date.now();
        sending = setInterval(() => (pages.period ? show() : sends.add('sign of life', user.present().then(answer => answer.status), false)), pages.period ?? 10000);
        await (reason ? leave(name, LEAVES[reason], watchedFor, { assistant, user, link }) : stay(name, { assistant, from }));
        clearInterval(sending);
        const answered = await until(() => sends.pending.size === 0, 30000);
        console.log(`${name}: ${sends.pages} pages accepted after the first, ${sends.refused} sends refused after the stop, ${sends.failures.length} failed`);
        check(`${name}: every send is answered`, answered);
        check(`${name}: no send fails without a reason (${sends.failures.length}: ${[...new Set(sends.failures.map(failure => failure.replace(/^page \d+/, 'a page')))].join('; ')})`,
            sends.failures.length === 0);
        // Pages that change: the first one sent over the slow link does not show that the following ones go out.
        check(`${name}: pages go out while the session is alive`, sends.pages > (pages.period ? 1 : 0));
        const protocols = [...new Set((await assistant.requests()).map(request => request.protocol).filter(Boolean))];
        check(`${name}: the browser used ${protocol} alone (${protocols})`, protocols.length === 1 && protocols[0] === protocol);
        check(`${name}: all of it through one connection (${link.connections} more)`, protocol !== 'h2' || reason === 'the link dies' || link.connections === 0);
        await assistant.close();
    } catch (error) {
        check(`${name}: no error (${error.message})`, false);
    } finally {
        clearInterval(sending);
        user?.close();
        link.close();
        sample.stop();
    }
}

// The browser trusts that certificate as any other: over one it only put up with, it does not share an HTTP/2 connection.
// About three seconds after it starts, the browser loads its settings and leaves every connection it has for new ones; it does so
// later as well when it updates its components.
const browser = await openBrowser([`--ignore-certificate-errors-spki-list=${print}`, '--disable-component-update']);
await pause(6000);
if (extent === 'all') {
    for (const protocol of ['h2', 'http/1.1']) {
        for (const pages of [CHANGING, LARGE]) {
            for (const reason of Object.keys(LEAVES)) {
                await run(browser, protocol, pages, reason, 30000);
            }
        }
        await run(browser, protocol, LARGE, null);
    }
} else {
    await Promise.all(['signed out', 'stopped by the user'].map(reason => run(browser, 'h2', CHANGING, reason, 10000)));
}
await browser.close();
finish();
