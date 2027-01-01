// SPDX-License-Identifier: EUPL-1.2
// Drives an installed Chromium browser (Chrome, Edge or Chromium), without a window, through its remote debugging pipe,
// for the tests that need a real one. No dependency: Node.js 18 or later. The environment variable BROWSER_PATH names the
// browser to use; otherwise the usual places are searched, and finding none is a failure, never a skip.

import { spawn } from 'node:child_process';
import { accessSync, constants, mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, join } from 'node:path';

function isFile(path) {
    try {
        accessSync(path, constants.X_OK);
        return true;
    } catch {
        return false;
    }
}

function findBrowser() {
    if (process.env.BROWSER_PATH) {
        return process.env.BROWSER_PATH;
    }
    const names = ['google-chrome', 'google-chrome-stable', 'chromium', 'chromium-browser', 'microsoft-edge'];
    const places = process.platform === 'win32'
        ? [process.env.ProgramFiles, process.env['ProgramFiles(x86)'], process.env.LOCALAPPDATA].filter(Boolean)
            .flatMap(root => [join(root, 'Google/Chrome/Application/chrome.exe'), join(root, 'Microsoft/Edge/Application/msedge.exe')])
        : [...(process.env.PATH ?? '').split(delimiter).flatMap(folder => names.map(name => join(folder, name))),
            '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'];
    const found = places.find(isFile);
    if (!found) {
        throw new Error('These tests need Chrome, Edge or Chromium, and none was found. Install one, or name it in BROWSER_PATH.');
    }
    return found;
}

const PROFILE = 'lyra-browser-';

// A browser that is asked to end takes its other processes with it, one that is killed leaves them behind for a while: it has
// that long to end by itself, in milliseconds, more than it needs on a busy computer.
const CLOSE_TIMEOUT = 20000;
// A process of a browser that has just ended may hold a file for a moment: tried again for that long, which the retries of
// rmSync do not do for every error.
const RELEASE_TIMEOUT = 60000;

function removeProfile(profile) {
    const end = Date.now() + RELEASE_TIMEOUT;
    for (;;) {
        try {
            rmSync(profile, { recursive: true, force: true });
            return;
        } catch (error) {
            if (Date.now() > end) {
                throw error;
            }
            Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 200);
        }
    }
}

function isRunning(processId) {
    try {
        process.kill(processId, 0);
        return true;
    } catch (error) {
        return error.code !== 'ESRCH';
    }
}

// Nothing runs in a process that is killed: its profile, which carries its number, is removed by the next one.
function removeProfilesLeft() {
    for (const name of readdirSync(tmpdir())) {
        const owner = name.startsWith(PROFILE) && /^(\d+)-/.exec(name.slice(PROFILE.length));
        if (owner && !isRunning(Number(owner[1]))) {
            removeProfile(join(tmpdir(), name));
        }
    }
}

// more: other arguments for the browser.
export async function openBrowser(more = []) {
    const path = findBrowser();
    removeProfilesLeft();
    const profile = mkdtempSync(join(tmpdir(), `${PROFILE}${process.pid}-`));
    let browser = null;
    // Also after an error nobody caught; a signal that can be handled ends the process the same way.
    const cleanUp = () => {
        browser?.kill();
        removeProfile(profile);
    };
    process.once('exit', cleanUp);
    for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP']) {
        process.once(signal, () => process.exit(1));
    }
    browser = spawn(path, ['--headless=new', '--remote-debugging-pipe', `--user-data-dir=${profile}`, '--no-first-run',
        '--no-default-browser-check', '--window-size=1000,700', ...more, 'about:blank'], { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'] });
    const gone = new Promise(resolve => browser.once('exit', resolve));
    await new Promise((resolve, reject) => {
        browser.once('spawn', resolve);
        browser.once('error', reject);
    });
    const waiting = new Map();
    const loads = new Map();
    let last = 0;
    let text = '';
    browser.stdio[4].setEncoding('utf8').on('data', chunk => {
        text += chunk;
        for (let end; (end = text.indexOf('\0')) >= 0; text = text.slice(end + 1)) {
            const message = JSON.parse(text.slice(0, end));
            if (message.id) {
                const { resolve, reject, method } = waiting.get(message.id);
                waiting.delete(message.id);
                message.error ? reject(new Error(`${method}: ${message.error.message}`)) : resolve(message.result);
            } else if (message.method === 'Page.loadEventFired') {
                loads.get(message.sessionId)?.();
            }
        }
    });
    gone.then(code => waiting.forEach(({ reject }) => reject(new Error(`The browser stopped (${code}).`))));
    const command = (method, params = {}, sessionId = undefined) => new Promise((resolve, reject) => {
        waiting.set(++last, { resolve, reject, method });
        browser.stdio[3].write(`${JSON.stringify({ id: last, method, params, sessionId })}\0`);
    });

    // A tab. before: a script run in every document ahead of its own scripts. apart: in a window of its own, drawn and with
    // the focus whatever the others do, so several can be used at the same time.
    async function newTab({ before = '', width = 1000, height = 700, apart = false } = {}) {
        const { targetId } = await command('Target.createTarget', { url: 'about:blank', newWindow: apart });
        const { sessionId } = await command('Target.attachToTarget', { targetId, flatten: true });
        const call = (method, params) => command(method, params, sessionId);
        await call('Page.enable');
        await call('Emulation.setFocusEmulationEnabled', { enabled: apart });
        await call('Page.addScriptToEvaluateOnNewDocument', { source: before });
        const loaded = () => new Promise(resolve => loads.set(sessionId, resolve));
        let closing = null;
        const tab = {
            call,
            resize: (newWidth, newHeight, mobile = false) => call('Emulation.setDeviceMetricsOverride', { width: newWidth, height: newHeight, deviceScaleFactor: 1, mobile }),
            async open(url) {
                const load = loaded();
                await call('Page.navigate', { url });
                await load;
            },
            async reload() {
                const load = loaded();
                await call('Page.reload');
                await load;
            },
            // Runs a script as if the user had just clicked, which full screen asks for, and gives its value.
            async run(expression) {
                const { result, exceptionDetails } = await call('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, userGesture: true });
                if (exceptionDetails) {
                    throw new Error(exceptionDetails.exception?.description ?? exceptionDetails.text);
                }
                return result.value;
            },
            // hold: how long the button, the finger or the key stays down, in milliseconds.
            async click(x, y, hold = 0) {
                await call('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 });
                await new Promise(resolve => setTimeout(resolve, hold));
                await call('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 });
            },
            async touch(x, y, hold = 0) {
                await call('Emulation.setTouchEmulationEnabled', { enabled: true });
                await call('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] });
                await new Promise(resolve => setTimeout(resolve, hold));
                await call('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
            },
            // key: 'Enter', ' ' or 'Tab'. repeats: how many times the key repeats while it is held down.
            async key(key, hold = 0, repeats = 0) {
                const [code, windowsVirtualKeyCode, text] = { Enter: ['Enter', 13, '\r'], ' ': ['Space', 32, ' '], Tab: ['Tab', 9] }[key];
                for (let count = 0; count <= repeats; count++) {
                    await call('Input.dispatchKeyEvent', { type: text ? 'keyDown' : 'rawKeyDown', key, code, windowsVirtualKeyCode, text, autoRepeat: count > 0 });
                }
                await new Promise(resolve => setTimeout(resolve, hold));
                await call('Input.dispatchKeyEvent', { type: 'keyUp', key, code, windowsVirtualKeyCode });
            },
            front: () => call('Page.bringToFront'),
            close: () => (closing ??= command('Target.closeTarget', { targetId })),
        };
        await tab.resize(width, height);
        return tab;
    }

    return {
        newTab,
        async close() {
            // It may be gone before its answer is read, which is what is asked for.
            await Promise.race([command('Browser.close').then(() => gone, () => gone), new Promise(resolve => setTimeout(resolve, CLOSE_TIMEOUT))]);
            browser.kill();
            await gone;
            removeProfile(profile);
            process.off('exit', cleanUp);
        },
    };
}
