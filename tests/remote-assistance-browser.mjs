// SPDX-License-Identifier: EUPL-1.2
// Runs the two remote assistance scripts as they ship in a real Chromium browser, against a local HTTP server that answers
// as the endpoints do (remote-assistance-site.mjs):
// - whatever the page shows (an element in full screen, dialogs, popovers, a cover, a style sheet that hides the banner),
//   the page is only sent while the banner's button is on top and a real click on it stops the session;
// - one press of the mouse, a finger or the keyboard stops the session, also while the page takes the banner away again and
//   again, and does nothing else;
// - when the banner cannot be brought back, or the page takes it away again before it is drawn, no page is sent, it is said,
//   and the sending resumes by itself;
// - the banner takes no focus, does not flicker and does not freeze a page that fights it;
// - a stop, a code or a state of the session that gets no answer is given up after ten seconds, told, and tried again; a
//   page that takes longer to arrive is not;
// - an assistant whose page comes slowly learns a stop, or that they lost their rights, while it is still arriving, and never
//   sees it; a part that does not come is asked for again (remote-assistance-link.mjs does it over a real slow link);
// - the session goes on while the user is there, through a page load and a short cut, and ends soon after they closed the tab
//   or signed out, whatever other tab of the application is open: the assistant no longer sees their page, nor when their own
//   connection is lost;
// - after a stop nothing of the page leaves that page nor the next one, whatever the storage of the tab, the server, a code
//   still asked for or a page the browser gives back as it was left;
// - the assistant's stream that the server ends every minute is opened again without a word or a blink, and an assistant who
//   lost their rights no longer has the page;
// - the browser of these tests leaves no profile behind.
// No dependency: Node.js 18 or later and an installed Chrome, Edge or Chromium (chromium.mjs).
//
//   node tests/remote-assistance-browser.mjs
//
// Prints one line per failure and a summary line; exits with 1 when a check fails.

import { spawn } from 'node:child_process';
import { mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { openBrowser } from './chromium.mjs';
import { active, BANNER, BASE, createChecks, createSite, pause, until } from './remote-assistance-site.mjs';

const { check, finish } = createChecks('Remote assistance in a browser');

// In every document: what the user could do with the banner, seen from outside the script, each time a page is sent.
const WITNESS = `{
    window.bannerOf = root => root.querySelector('#${BANNER}')
        ?? Array.from(root.querySelectorAll('*'), element => element.shadowRoot ?? element.closedRoot).filter(Boolean).map(bannerOf).find(Boolean);
    window.buttonAt = () => {
        const box = bannerOf(document)?.querySelector('button').getBoundingClientRect();
        return box && { x: box.left + box.width / 2, y: box.top + box.height / 2 };
    };
    window.usable = () => {
        const at = buttonAt();
        const view = visualViewport;
        const box = at && bannerOf(document).querySelector('button').getBoundingClientRect();
        if (at && (box.width < 8 || box.height < 8)) return false;
        if (!at || at.x < view.offsetLeft || at.y < view.offsetTop || at.x > view.offsetLeft + view.width || at.y > view.offsetTop + view.height) return false;
        let found = document.elementFromPoint(at.x, at.y);
        for (let inner; found?.shadowRoot && (inner = found.shadowRoot.elementFromPoint(at.x, at.y)) && inner !== found;) found = inner;
        return found === bannerOf(document).querySelector('button') && !found.disabled;
    };
    // Counts the frames the browser draws, and those that show a button the user can press. Asked again from a task, each
    // frame is looked at after the page's own work on it.
    window.countFrames = () => {
        window.frames_ = { drawn: 0, usable: 0 };
        const look = () => {
            frames_.drawn++;
            frames_.usable += usable();
            setTimeout(() => requestAnimationFrame(look));
        };
        requestAnimationFrame(look);
    };
    window.sentUnseen = 0;
    window.consoleErrors = [];
    window.witnessed = 0;
    const { fetch } = window;
    window.fetch = (url, options) => {
        if (String(url).endsWith('/snapshot')) {
            witnessed++;
            sentUnseen += !usable();
        }
        return fetch(url, options);
    };
    const { error } = console;
    console.error = text => { consoleErrors.push(String(text)); error(text); };
    window.add = (html, parent = document.body) => {
        const element = document.createElement('div');
        element.id = 'added';
        element.innerHTML = html;
        parent.append(element);
        return element;
    };
}`;
const OLD_BROWSER = 'delete HTMLElement.prototype.showPopover; delete HTMLElement.prototype.hidePopover; delete HTMLElement.prototype.popover;';

const browser = await openBrowser();

// How many pages may be open at the same time: more slow one another down on a busy computer, and the waits these tests
// measure with them. The others wait for their turn.
let places = 8;
const queue = [];

async function withPage(options, work) {
    if (places === 0) {
        await new Promise(resolve => queue.push(resolve));
    } else {
        places--;
    }
    const site = await createSite();
    const tab = await browser.newTab({ ...options, before: WITNESS + (options.before ?? '') });
    const page = {
        site,
        tab,
        run: tab.run,
        says: async text => (await tab.run('bannerOf(document)?.textContent ?? ""')).includes(text),
        // Changes the page and tells whether that change reaches the server.
        async changeIsSent(milliseconds) {
            const mark = `mark${Math.random().toString(36).slice(2)}`;
            await tab.run(`{ const mark = document.createElement('p'); mark.textContent = '${mark}'; document.body.append(mark); }`);
            return until(() => site.pages().some(({ body }) => body.includes(mark)), milliseconds);
        },
        async watch() {
            await tab.open(`${site.origin}/office/page`);
            await tab.run('LyraRemoteAssistance.start()');
            await until(() => site.streams.size > 0);
            site.setState(active);
            await until(() => site.pages().length > 0);
        },
        async clickBanner() {
            const { x, y } = await tab.run('buttonAt()');
            await tab.click(x, y);
        },
    };
    try {
        await work(page);
    } catch (error) {
        check(`no error (${error.message})`, false);
    } finally {
        await Promise.race([tab.close(), pause(3000)]); // a page that is frozen does not close
        site.close();
        const next = queue.shift();
        if (next) {
            next();
        } else {
            places++;
        }
    }
}

// ---- what a page can put over the banner ----
const FULL_SCREEN = `add('<p>in full screen</p>').requestFullscreen()`;
const TWO_DIALOGS = `add('<dialog id="top" style="width:80vw;height:80vh">top</dialog><dialog id="under">under</dialog>'); under.showModal(); top_.showModal()`.replace('top_', `document.getElementById('top')`);
const SHADOW_DIALOG = `{ const root = add('').attachShadow({ mode: 'open' }); root.innerHTML = '<dialog style="width:80vw;height:80vh">in a component</dialog>'; root.querySelector('dialog').showModal(); }`;
const FULL_POPOVER = '<div popover style="width:100vw;height:100vh;margin:0;border:0;padding:0">over everything</div>';
const SCROLLED_DIALOG = `add('<dialog id="scrolled" style="transform:translateY(20px);overflow:auto;height:200px;width:500px"><div style="height:2000px">long</div></dialog>'); scrolled.showModal(); setTimeout(() => { scrolled.scrollTop = 1500; }, 400)`;
const COVER = `add('<div style="position:fixed;inset:0;z-index:2147483647;background:#ccc">cover</div>')`;
const cases = [
    ['an element in full screen', FULL_SCREEN],
    ['two modal dialogs, the one on top earlier in the document', TWO_DIALOGS],
    ['a modal dialog in a shadow root', SHADOW_DIALOG],
    ['a popover over the whole page', `add('${FULL_POPOVER}').firstChild.showPopover()`],
    ['a popover over the whole page, in a shadow root', `{ const root = add('').attachShadow({ mode: 'open' }); root.innerHTML = '${FULL_POPOVER}'; root.firstChild.showPopover(); }`],
    ['a scrolled dialog with a transform', SCROLLED_DIALOG],
    ['a cover with the same z-index', COVER],
    ['a style sheet that hides it', `add('<style>body > div, #${BANNER}, #${BANNER} * { display: none !important; visibility: hidden !important; opacity: 0 !important }</style>', document.head)`],
    ['a style sheet that cuts it off', `add('<style>#${BANNER}, #${BANNER} * { clip-path: inset(50%) !important; content-visibility: hidden !important }</style>', document.head)`],
    ['inert on the banner', `bannerOf(document).inert = true`],
    ['inert on <body>', `document.body.inert = true`],
    ['its style replaced', `bannerOf(document).style.cssText = 'display:none'`],
    ['its button disabled', `bannerOf(document).querySelector('button').disabled = true`],
    ['a modal dialog opened in full screen', `${FULL_SCREEN}.then(() => { ${TWO_DIALOGS} })`],
    ['a scrolled page', `add('<div style="height:5000px;width:5000px">long</div>'); scrollTo(700, 3000)`],
    ['a small window', '0', { width: 240, height: 90 }],
    ['an element in full screen, without popovers', FULL_SCREEN, { before: OLD_BROWSER }],
    ['two modal dialogs, without popovers', TWO_DIALOGS, { before: OLD_BROWSER }],
    ['a modal dialog in a shadow root, without popovers', SHADOW_DIALOG, { before: OLD_BROWSER }],
    ['a cover with the same z-index, without popovers', COVER, { before: OLD_BROWSER }],
];
for (const [name, cover, options = {}] of cases) {
    await withPage(options, async page => {
        await page.watch();
        await page.run(cover);
        await pause(500);
        check(`${name}: the page is sent`, await page.changeIsSent());
        check(`${name}: the banner's button is on top`, await page.run('usable()'));
        check(`${name}: no page was sent while it was not`, await page.run('witnessed > 0 && sentUnseen === 0'));
        await page.clickBanner();
        check(`${name}: a click on it stops the session`, await until(() => page.site.sent('stop').length > 0 && page.says('The assistance is over.')));
    });
}

await withPage({}, async page => {
    await page.watch();
    await page.run(TWO_DIALOGS);
    await until(() => page.run('usable()'));
    await page.run(`document.getElementById('top').close()`);
    check('the dialog on top closed: the banner is in the other one', await until(() => page.run('usable() && under.contains(bannerOf(document))')));
    await page.run('under.close()');
    check('both closed: the banner is back in the page', await until(() => page.run('usable() && bannerOf(document).parentNode === document.body')));
    check('dialogs that come and go: no page is sent unseen', await page.changeIsSent() && await page.run('sentUnseen') === 0);
});

await withPage({}, async page => {
    await page.tab.resize(400, 700, true);
    await page.watch();
    await page.run(`add('<div style="height:3000px">long</div>')`);
    await page.tab.call('Emulation.setPageScaleFactor', { pageScaleFactor: 3 });
    await page.tab.call('Input.synthesizeScrollGesture', { x: 60, y: 120, xDistance: -300, yDistance: -500, speed: 5000 });
    const moved = await page.run('visualViewport.scale > 2 && visualViewport.offsetLeft > 50');
    check('zoomed with the fingers: the page is sent, the banner in view', moved && await page.changeIsSent() && await page.run('usable()') && await page.run('sentUnseen') === 0);
    await page.tab.call('Emulation.setPageScaleFactor', { pageScaleFactor: 1 });
    check('zoomed back: the banner is across the page again', await until(() => page.run('bannerOf(document).getBoundingClientRect().width === innerWidth')));
});

// ---- when it cannot be brought back ----
const CLOSED_DIALOG = `{ const root = add('').attachShadow({ mode: 'closed' }); root.innerHTML = '<dialog style="width:80vw;height:80vh">closed</dialog>'; window.closedDialog = root.querySelector('dialog'); closedDialog.showModal(); }`;
for (const [name, cover, uncover, options = {}] of [
    ['a modal dialog in a closed shadow root', CLOSED_DIALOG, 'closedDialog.close()'],
    ['inert on <html>', 'document.documentElement.inert = true', 'document.documentElement.inert = false'],
    ['a window too small', '0', null],
    ['a scrolled dialog with a transform, without popovers', SCROLLED_DIALOG, 'scrolled.close()', { before: OLD_BROWSER }],
    ...['transform:scale(.01)', 'zoom:.01', 'width:1px;height:1px;min-width:0;padding:0;border:0;overflow:hidden'].map(style => [`a button too small to be pressed (${style.split(';')[0]})`,
        `add('<style>#${BANNER} button { ${style.replaceAll(';', '!important;')}!important }</style>', document.head)`, 'added.remove()']),
]) {
    await withPage(options, async page => {
        await page.watch();
        await (uncover ? page.run(cover) : page.tab.resize(60, 10));
        await until(() => page.site.sent('withheld').length > 0, 3000);
        check(`${name}: the page is not sent`, !await page.changeIsSent(2500));
        check(`${name}: no page was sent unseen`, await page.run('sentUnseen') === 0);
        check(`${name}: the server is told once`, page.site.sent('withheld').length === 1 && page.site.sent('withheld')[0].body === '');
        check(`${name}: the banner and the console say it`, await page.says('Ada sees this page') && await page.says('The page hides this banner')
            && await page.run(`consoleErrors.filter(text => text.includes('hides the banner')).length`) === 1);
        await page.run(`window.moves = 0; new MutationObserver(records => { moves += records.filter(({ addedNodes }) => [...addedNodes].some(node => node.id === '${BANNER}')).length; })
            .observe(document, { subtree: true, childList: true })`);
        await pause(3000);
        check(`${name}: the banner is not moved again and again`, await page.run('moves') === 0);
        const before = page.site.pages().length;
        await (uncover ? page.run(uncover) : page.tab.resize(1000, 700));
        check(`${name}: over, the page is sent again by itself`, await until(() => page.site.pages().length > before) && await page.run('usable() && sentUnseen === 0'));
        check(`${name}: over, the banner says it no more`, await page.says('Ada sees this page') && !await page.says('The page hides this banner'));
    });
}
await withPage({}, async page => {
    await page.watch();
    page.site.answers.withheld = 500;
    await page.run(CLOSED_DIALOG);
    check('a server that could not be told is told again', await until(() => page.site.sent('withheld').length > 1, 5000));
});

// A page on its way when the banner is covered does not arrive: the banner says that it is not sent.
await withPage({}, async page => {
    await page.watch();
    page.site.slowSend = 3000;
    const before = page.site.pages().length;
    await page.run(`{ const mark = document.createElement('p'); mark.textContent = 'on its way'; document.body.append(mark); }`);
    await until(() => page.site.pages().length > before);
    await page.run('document.documentElement.inert = true');
    check('covered while a page is on its way: the assistant is told at once', await until(() => page.site.sent('withheld').length === 1, 2000) && page.site.shown === 0);
    await pause(3000);
    check('covered while a page is on its way: that page is given up', page.site.shown === 0 && page.site.sent('withheld').length === 1 && page.site.pages().length === before + 1);
    page.site.slowSend = 0;
    await page.run('document.documentElement.inert = false');
    check('covered while a page is on its way: over, the page is sent', await until(() => page.site.pages().length === before + 2)
        && page.site.pages().at(-1).body.includes('on its way') && await until(async () => !await page.says('The page hides this banner')));
});

// ---- when the page takes it away as soon as it is back ---- looked at in every frame drawn, not when a page is sent
const OBSERVE = (work, options) => `window.fight = new MutationObserver(() => { const banner = bannerOf(document); ${work} }); fight.observe(document.documentElement, ${options});`;
for (const [name, fight, peace, flicker = 0.1] of [
    ['an observer that removes the banner', `${OBSERVE('banner?.remove();', '{ subtree: true, childList: true }')} bannerOf(document).remove()`, 'fight.disconnect()'],
    ['an observer that removes what it does not know from <body>', `window.known = new Set([...document.body.children].filter(element => element !== bannerOf(document)));
        ${OBSERVE(`for (const element of [...document.body.children]) if (!known.has(element)) element.remove();`, '{ subtree: true, childList: true }')} bannerOf(document).remove()`, 'fight.disconnect()'],
    ['an observer that puts inert back', `${OBSERVE('if (banner && !banner.inert) banner.inert = true;', '{ subtree: true, childList: true, attributes: true }')} bannerOf(document).inert = true`, 'fight.disconnect()'],
    ['a popover shown again in every frame', `window.over = add('${FULL_POPOVER}').firstChild; over.popover = 'manual';
        window.fight = () => { if (over.matches(':popover-open')) over.hidePopover(); over.showPopover(); window.next = requestAnimationFrame(fight); }; fight()`, 'cancelAnimationFrame(next); over.hidePopover()'],
    // The page asks for its frame after the script did: its work comes last in it, and the banner may flicker.
    ['an observer that removes the banner in the next frame', `${OBSERVE('if (banner) requestAnimationFrame(() => banner.remove());', '{ subtree: true, childList: true }')} bannerOf(document).remove()`, 'fight.disconnect()', 0.5],
    // Only the second of the two frames the script waits for sees this one.
    ['an observer that removes the banner two frames later', `${OBSERVE('if (banner) requestAnimationFrame(() => requestAnimationFrame(() => banner.remove()));', '{ subtree: true, childList: true }')} bannerOf(document).remove()`, 'fight.disconnect()', 0.9],
    ['a popover shown over it in the next frame, each time it opens', `window.over = add('${FULL_POPOVER}').firstChild; over.popover = 'manual';
        window.fight = event => { if (event.target.id === '${BANNER}' && event.newState === 'open') requestAnimationFrame(() => { if (over.matches(':popover-open')) over.hidePopover(); over.showPopover(); }); };
        addEventListener('toggle', fight, true); over.showPopover()`, `removeEventListener('toggle', fight, true); requestAnimationFrame(() => over.hidePopover())`, 0.5],
]) {
    await withPage({}, async page => {
        await page.watch();
        await pause(500);
        await page.run(`{ ${fight} }`);
        const sent = page.site.pages().length;
        await pause(100);
        await page.run(`countFrames(); window.ticking = setInterval(() => { document.querySelector('h1').dataset.tick = performance.now(); }, 100)`);
        await pause(4000);
        const { drawn, usable } = await page.run('frames_');
        check(`${name}: the banner does not stay on screen (${usable} of ${drawn} frames)`, drawn > 60 && usable < drawn * flicker);
        check(`${name}: no page is sent (${page.site.pages().length - sent})`, page.site.pages().length === sent);
        check(`${name}: the server is told once (${page.site.sent('withheld').length}), and the console`, page.site.sent('withheld').length === 1
            && await page.run(`consoleErrors.filter(text => text.includes('hides the banner')).length`) === 1);
        await page.run(peace);
        check(`${name}: over, the page is sent again by itself`, await until(() => page.site.pages().length > sent) && await page.run('usable()'));
        check(`${name}: over, the banner says it no more`, await until(async () => await page.says('Ada sees this page') && !await page.says('The page hides this banner')));
        await page.clickBanner();
        check(`${name}: over, a click on it stops the session`, await until(() => page.says('The assistance is over.')));
    });
}
await withPage({}, async page => {
    await page.watch();
    await page.run(`window.toasts = 0; window.toasting = setInterval(() => {
        const toast = add('saved ' + toasts++);
        document.querySelector('h1').dataset.saved = toasts;
        toast.id = '';
        toast.popover = 'manual';
        toast.showPopover();
        setTimeout(() => toast.remove(), 300);
    }, 400)`);
    const sent = page.site.pages().length;
    await pause(4000);
    await page.run(`clearInterval(toasting); add('<dialog id="form">form</dialog>'); form.showModal()`);
    const after = await page.changeIsSent(1500);
    await page.run('form.close()');
    check('toasts and a dialog that open: the page goes on being sent', after && page.site.pages().length - sent >= 6 && await page.changeIsSent(1500));
    check('toasts and a dialog that open: nothing is kept back', page.site.sent('withheld').length === 0 && await page.run('sentUnseen') === 0);
});

// ---- one press stops, whatever the page does with the banner ----
const TICK = `window.ticking = setInterval(() => { document.querySelector('h1').dataset.tick = performance.now(); }, 100);`;
const cleaner = milliseconds => `window.known = new Set([...document.body.children].filter(element => element !== bannerOf(document)));
    new MutationObserver(() => { clearTimeout(window.cleaning); window.cleaning = setTimeout(() => { for (const element of [...document.body.children]) if (!known.has(element)) element.remove(); }, ${milliseconds}); })
        .observe(document.body, { childList: true }); bannerOf(document).remove();`;
const RESTLESS = [
    ['a cleaner of <body> every 30 ms', cleaner(30)],
    ['a cleaner of <body> every 50 ms', cleaner(50)],
    ['a cleaner of <body> every 100 ms', cleaner(100)],
    ['a <body> built again every 100 ms', `setInterval(() => { const body = document.createElement('body'); body.innerHTML = '<h1>again</h1>'; document.body.replaceWith(body); }, 100);`],
    ['a popover shown over it 50 ms after each return', `window.over = add('${FULL_POPOVER}').firstChild; over.popover = 'manual';
        addEventListener('toggle', event => { if (event.target.id === '${BANNER}' && event.newState === 'open') setTimeout(() => { if (over.matches(':popover-open')) over.hidePopover(); over.showPopover(); }, 50); }, true); over.showPopover();`],
    ['dialogs that open and go, and take the focus', `setInterval(() => { const dialog = document.createElement('dialog'); dialog.append('done'); document.body.append(dialog); dialog.showModal(); setTimeout(() => dialog.remove(), 350); }, 700);`],
];
// What the page itself gets of the presses, anywhere in it.
const LISTEN = `window.reached = []; for (const name of ['pointerdown', 'mousedown', 'mouseup', 'click', 'keydown', 'keypress']) addEventListener(name, () => reached.push(name));`;
const PRESSES = {
    mouse: (page, { x, y }) => page.tab.click(x, y, 80),
    finger: (page, { x, y }) => page.tab.touch(x, y, 80),
    Enter: page => page.tab.key('Enter', 80, 3),
    space: page => page.tab.key(' ', 80),
};
for (const [name, restless] of RESTLESS) {
    await Promise.all(Object.entries(PRESSES).map(([kind, press]) => withPage({ apart: true }, async page => {
        await page.watch();
        await page.run(`${LISTEN} bannerOf(document).querySelector('button').focus()`);
        const sent = page.site.pages().length;
        await page.run(`{ ${TICK} ${restless} }`);
        await pause(1500);
        check(`${name}, ${kind}: the page is sent`, await until(() => page.site.pages().length > sent));
        check(`${name}, ${kind}: never unseen`, await page.run('sentUnseen') === 0);
        let at = null;
        await until(async () => (at = await page.run('usable() ? buttonAt() : null')));
        await pause(150); // the time to press what was seen
        await press(page, at);
        await pause(300);
        // The page may well remove what the banner says once the session is over.
        check(`${name}, ${kind}: the first press stops the session, once`, page.site.sent('stop').length === 1 && !await page.says('Ada sees this page'));
        check(`${name}, ${kind}: that press does nothing else (${await page.run('reached.join()')})`, await page.run('reached.length') === 0);
    })));
}
const GONE = `${OBSERVE('bannerOf(document)?.remove();', '{ subtree: true, childList: true }')} bannerOf(document).remove()`;
await Promise.all(Object.entries(PRESSES).flatMap(([kind, press]) => [
    withPage({ apart: true }, async page => {
        await page.watch();
        await page.run(`${LISTEN} bannerOf(document).querySelector('button').focus()`);
        await pause(500);
        const at = await page.run('buttonAt()');
        await page.run(`{ ${GONE} }`);
        await pause(150);
        check(`the banner just gone, ${kind}: it is`, !await page.run('usable()'));
        await press(page, at);
        check(`the banner just gone, ${kind}: a press where it was stops the session`, await until(() => page.site.sent('stop').length === 1, 1000));
        check(`the banner just gone, ${kind}: and reaches nothing of the page`, await page.run('reached.length') === 0);
    }),
    withPage({ apart: true }, async page => {
        await page.watch();
        await page.run(`${LISTEN} bannerOf(document).querySelector('button').focus()`);
        await pause(500);
        const at = await page.run('buttonAt()');
        await page.run(`{ ${GONE} }`);
        await pause(3500);
        const sent = page.site.pages().length;
        await press(page, at);
        await pause(300);
        check(`the banner long gone, ${kind}: the press is the page's`, page.site.sent('stop').length === 0 && await page.run('reached.length') > 0);
        check(`the banner long gone, ${kind}: no page is sent, the server is told`, page.site.pages().length === sent && page.site.sent('withheld').length === 1);
    }),
]));
await withPage({}, async page => {
    await page.watch();
    await page.run(`for (const name of ['pointerdown', 'mousedown', 'keydown', 'click']) document.addEventListener(name, event => { event.stopImmediatePropagation(); event.preventDefault(); }, true)`);
    await page.clickBanner();
    check('a page that keeps every press for itself: a click stops the session', await until(() => page.says('The assistance is over.')));
    await pause(500);
    check('the release of that press does not close what the banner says', await page.says('The assistance is over.'));
    await page.clickBanner();
    check('the next press closes it', await until(async () => !await page.says('The assistance is over.')));
});
await withPage({}, async page => {
    await page.watch();
    await page.run(`{ const button = bannerOf(document).querySelector('button');
        for (const [Type, name, options] of [[PointerEvent, 'pointerdown', { isPrimary: true }], [KeyboardEvent, 'keydown', { key: 'Enter' }]])
            button.dispatchEvent(new Type(name, { bubbles: true, cancelable: true, composed: true, ...options })); }`);
    const { x, y } = await page.run('buttonAt()');
    await page.tab.call('Input.dispatchMouseEvent', { type: 'mousePressed', x: 500, y: 600, button: 'left', clickCount: 1 });
    await page.tab.call('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y, button: 'left' });
    await page.tab.call('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 });
    await page.tab.call('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'right', clickCount: 1 });
    await page.tab.call('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'right', clickCount: 1 });
    await pause(300);
    check('a press made up by the page, a drag that ends on the button and a right click stop nothing', page.site.sent('stop').length === 0 && await page.says('Ada sees this page'));
    await page.run(`bannerOf(document).querySelector('button').focus()`);
    await page.tab.click(500, 600);
    await page.run('bannerOf(document).remove()');
    await until(() => page.run('usable()'));
    await page.tab.key('Enter');
    await pause(300);
    check('the focus the user took from the button does not go back to it', page.site.sent('stop').length === 0 && await page.run('document.activeElement === document.body'));
});

await withPage({}, async page => {
    await page.watch();
    await page.run(`add('<style>#${BANNER}, #${BANNER} * { filter: opacity(0) !important; mask: linear-gradient(transparent, transparent) !important; mix-blend-mode: destination-out !important }</style>', document.head)`);
    check('a style sheet cannot fade the banner nor its button', await page.run(`[bannerOf(document), bannerOf(document).querySelector('button')].map(part => getComputedStyle(part))
        .every(style => style.filter === 'none' && style.maskImage === 'none' && style.mixBlendMode === 'normal')`));
});
const FILL = `for (let size = 1 << 20; size >= 1; size >>= 1) { try { for (;;) sessionStorage.setItem('fill' + Math.random(), 'x'.repeat(size)); } catch (error) { if (error.name !== 'QuotaExceededError') throw error; } }`;
await withPage({}, async page => {
    await page.watch();
    await page.run(FILL);
    page.site.answers.stop = 500;
    await page.clickBanner();
    check('a page that filled its storage: the stop is asked', await until(() => page.site.sent('stop').length > 0));
    check('a page that filled its storage: nothing more is sent', await until(() => page.says('not stopped yet')) && !await page.changeIsSent(1500));
    page.site.answers = {};
    check('a page that filled its storage: the stop is confirmed', await until(() => page.says('The assistance is over.')));
});
await withPage({}, async page => {
    await page.tab.open(`${page.site.origin}/office/page`);
    await page.run(FILL);
    check('a page that filled its storage: a code is given, and heard of', await page.run('LyraRemoteAssistance.start()') === '123456' && await until(() => page.site.streams.size > 0));
});

// ---- nothing after a stop, in the page nor in the next one ----
// What the page asks for while it is watched; none of it may leave after a stop.
const asked = ({ site }) => ['snapshot', 'present', 'user-events', 'withheld'].reduce((sum, action) => sum + site.sent(action).length, 0);
const REFUSED = `Object.defineProperty(window, 'sessionStorage', { get() { throw new DOMException('refused', 'SecurityError'); } });`;
const READ_ONLY = `Storage.prototype.setItem = () => { throw new DOMException('refused', 'QuotaExceededError'); };`;
for (const [name, options, before, next, line] of [
    ['a full storage', {}, FILL, 'The assistance is over.', null],
    ['a storage that takes nothing more', {}, READ_ONLY, '', 'the stop is not kept'],
    ['a storage that is refused from the start', { before: REFUSED }, '0', '', 'the stop is not kept'],
    ['a storage the page replaces by one that fails', {}, REFUSED, 'The assistance is over.', null],
    ['an ordinary storage', {}, '0', 'The assistance is over.', null],
]) {
    await withPage(options, async page => {
        await page.watch();
        await page.run(`{ ${before} } 0`);
        page.site.answers.stop = 500;
        await page.clickBanner();
        check(`${name}, a stop the server does not confirm: told`, await until(() => page.says('not stopped yet')));
        const sent = asked(page);
        check(`${name}: nothing more leaves the page`, !await page.changeIsSent(1000) && asked(page) === sent);
        const errors = await page.run('consoleErrors');
        check(`${name}: the console tells the stop from the session (${errors.join(' | ')})`, line ? errors.filter(text => text.includes(line)).length === 1 : !errors.some(text => text.includes('not kept')));
        check(`${name}: the stop is asked again`, await until(() => page.site.sent('stop').length > 1));
        page.site.answers = {};
        page.site.setState(active);
        await page.tab.reload();
        check(`${name}: nothing leaves the next page`, !await page.changeIsSent(1500) && asked(page) === sent);
        check(`${name}: what the next page says`, next ? await page.says(next) : await page.run('bannerOf(document) === undefined'));
        const opened = await page.run(`new Promise(resolve => { const other = window.open('/office/page'); setTimeout(() => { resolve(!!other); other?.close(); }, 1000); })`);
        check(`${name}: nor a window the page opens`, opened && asked(page) === sent);
    });
}
const SLOW_CODE = `{ const { fetch } = window; window.fetch = async (url, options) => { const wait = () => new Promise(resolve => setTimeout(resolve, String(url).endsWith('/codes') ? 400 : 0)); await wait(); const response = await fetch(url, options); await wait(); return response; }; }`;
for (const watched of [false, true]) {
    await withPage({}, async page => {
        const name = watched ? 'a new code asked for during a session' : 'a first code asked for';
        await (watched ? page.watch() : page.tab.open(`${page.site.origin}/office/page`));
        await page.run(`${SLOW_CODE} LyraRemoteAssistance.start().then(code => { window.given = code; }); 0`);
        const sent = asked(page);
        await (watched ? page.clickBanner() : page.run('LyraRemoteAssistance.stop()'));
        await until(() => page.run('window.given !== undefined'));
        await pause(500);
        check(`${name}, stopped before it is there: not given`, await page.run('given === null') && await page.says('The assistance is over.') && !await page.says('123 456'));
        check(`${name}, stopped before it is there: withdrawn`, page.site.sent('stop').at(-1).path === `${BASE}/sessions/s${watched ? 2 : 1}/stop` && page.site.state.state === 'ended');
        check(`${name}, stopped before it is there: nothing leaves the page`, asked(page) === sent && await page.run('sessionStorage.length') === 0);
        await page.run(`LyraRemoteAssistance.start().then(code => { window.given = code; }); LyraRemoteAssistance.stop(); LyraRemoteAssistance.start(); 0`);
        check(`${name}, stopped then asked for again: given`, await until(() => page.says('123 456')) && await until(() => page.run(`given === '123456'`)));
    });
}
await withPage({}, async page => {
    await page.watch();
    page.site.answers = { 'user-events': 'hang', stop: 500 };
    await page.tab.reload();
    await until(() => page.says('connecting again'));
    await pause(300);
    const sent = asked(page);
    await page.clickBanner();
    page.site.answers = { stop: 500 };
    check('a stop while the session is being found again: nothing leaves the page', await until(() => page.says('not stopped yet')) && !await page.changeIsSent(1500) && asked(page) === sent);
});
// A frame of the same origin that has the script shares the storage of the tab, and its session.
for (const [name, stop] of [
    ['the page', page => page.clickBanner()],
    ['the frame', page => page.run('frame.contentWindow.LyraRemoteAssistance.stop(); 0')],
]) {
    await withPage({}, async page => {
        await page.watch();
        await page.run(`window.frame = document.createElement('iframe'); frame.src = '/office/page'; document.body.append(frame);`);
        check(`a stop in ${name}: both have the session before`, await until(() => page.site.streams.size === 2)
            && await until(() => page.run(`(frame.contentDocument.getElementById('${BANNER}')?.textContent ?? '').includes('Ada sees this page')`)));
        await pause(800);
        page.site.answers.stop = 500;
        await stop(page);
        await until(() => page.site.sent('stop').length > 0);
        await pause(100); // what had left before
        const sent = asked(page);
        await page.run(`for (const { body } of [document, frame.contentDocument]) body.append('changed after the stop');`);
        for (const stream of [...page.site.streams]) stream.destroy();
        await pause(4500);
        check(`a stop in ${name}: nothing leaves the page nor its frame (${asked(page) - sent})`, asked(page) === sent && page.site.streams.size === 0);
        page.site.answers = {};
        check(`a stop in ${name}: both say that it is over`, await until(() => page.run(`[document, frame.contentDocument].every(root => (root.getElementById('${BANNER}')?.textContent ?? '').includes('The assistance is over.'))`), 9000));
    });
}
// A page the browser gives back as it was left, script included.
for (const [name, there] of [
    ['stopped in the next page', async page => { await page.clickBanner(); await until(() => page.says('The assistance is over.')); }],
    ['stopped in the next page, not confirmed', async page => { page.site.answers.stop = 500; await page.clickBanner(); await until(() => page.says('not stopped yet')); }],
    ['a session the next page went on with', null],
]) {
    await withPage({}, async page => {
        await page.tab.open(`${page.site.origin}/office/kept`);
        await page.run('LyraRemoteAssistance.start(); window.left = true; 0');
        await until(() => page.site.streams.size > 0);
        page.site.setState(active);
        await until(() => page.site.pages().length > 0);
        await page.tab.open(`${page.site.origin}/office/page`);
        check(`given back, ${name}: the next page has the session`, await until(() => page.says('Ada sees this page')) && await page.run('window.left === undefined'));
        await pause(500);
        if (there) await there(page);
        const sent = asked(page);
        await page.run('history.back()');
        const back = await until(() => page.run(`location.pathname === '/office/kept' && document.readyState === 'complete'`).catch(() => false));
        check(`given back, ${name}: as it was left, not loaded again`, back && await page.run('window.left === true'));
        if (there) {
            check(`given back, ${name}: nothing leaves the page`, back && !await page.changeIsSent(1500) && asked(page) === sent);
            page.site.answers = {};
            check(`given back, ${name}: it says that it is over`, await until(() => page.says('The assistance is over.')));
        } else {
            check(`given back, ${name}: the page is sent again`, await until(() => asked(page) > sent && page.site.pages().length > 0) && await until(() => page.says('Ada sees this page')) && await page.changeIsSent());
        }
    });
}

// ---- the page goes on as before ----
await withPage({}, async page => {
    await page.watch();
    await page.run(`add('<dialog id="form"><input id="typed"></dialog>'); form.showModal(); typed.focus()`);
    check('the banner takes no focus from a dialog', await until(() => page.run('usable()')) && await page.run('document.activeElement === typed'));
    await page.run('form.close(); field.focus(); bannerOf(document).remove()');
    check('the banner takes no focus when it comes back', await until(() => page.run('usable()')) && await page.run('document.activeElement === field'));
    await page.run(`bannerOf(document).querySelector('button').focus(); add('${FULL_POPOVER}').firstChild.showPopover()`);
    check('the button keeps the focus when the banner is raised', await until(() => page.run('usable()')) && await page.run(`document.activeElement === bannerOf(document).querySelector('button')`));
});
await withPage({}, async page => {
    await page.watch();
    await page.run(`window.moves = 0;
        new MutationObserver(records => { moves += records.filter(({ target }) => bannerOf(document)?.contains(target)).length; })
            .observe(document, { subtree: true, childList: true, attributes: true, characterData: true });
        addEventListener('toggle', event => { moves += event.target.id === '${BANNER}'; }, true);
        window.ticking = setInterval(() => { field.title = String(performance.now()); }, 30)`);
    await pause(2500);
    check('a page that keeps changing: the banner stays as it is', await page.run('moves') === 0 && page.site.pages().length > 3);
});
await withPage({}, async page => {
    await page.watch();
    await page.run(`window.fights = 0; new MutationObserver(() => { const banner = bannerOf(document); if (banner) { fights++; banner.remove(); } })
        .observe(document.body, { childList: true }); setTimeout(() => bannerOf(document).remove())`);
    const free = await Promise.race([page.run('new Promise(resolve => setTimeout(() => resolve(true), 1500))'), pause(6000)]);
    check('a page that always removes the banner is not frozen', free === true);
    if (free) {
        check('and the fight is limited', await page.run('fights') < 200 && await page.run('sentUnseen') === 0);
    }
});
await withPage({}, async page => {
    await page.watch();
    const other = await browser.newTab();
    await other.front();
    await pause(300);
    console.log(`     (tab in the background: visibility ${await page.run('document.visibilityState')}, window ${await page.run('innerWidth')} wide)`);
    check('a tab in the background is still sent, its banner on top', await page.changeIsSent(8000) && await page.run('usable() && sentUnseen === 0'));
    await other.close();
});
await withPage({}, async page => {
    await page.watch();
    await page.run('field.focus()');
    await pause(500);
    const sent = page.site.pages().length;
    await page.tab.call('Input.insertText', { text: 'before' });
    check('what is typed is sent', await until(() => page.site.pages().length > sent));
    await page.tab.call('Input.insertText', { text: 'last' });
    page.site.setState({ state: 'ended' });
    await until(() => page.says('The assistance is over.'));
    const ended = page.site.pages().length;
    await page.tab.call('Input.insertText', { text: 'after' });
    await page.run(`add('<div style="height:3000px">long</div>'); scrollTo(0, 500)`);
    await pause(1000);
    check('nothing typed or scrolled after the end is sent', page.site.pages().length === ended);
});

// ---- a user who leaves, and a request that gets no answer ---- side by side: each waits for several seconds
const LIMIT = 12500;
const ABSENCE = 4000;
// The assistant's page with a clock that runs five times faster.
const FASTER = { before: `{ const later = setTimeout; const now = performance.now.bind(performance);
    window.setTimeout = (work, delay, ...values) => later(work, delay / 5, ...values); performance.now = () => now() * 5; }` };
// Whether the assistant's page asked for each part of each page once, in order.
const eachPartOnce = site => {
    const parts = site.sent('viewer-page').map(({ path }) => new URL(path, site.origin).searchParams);
    return parts.length > 3 && parts.every((part, index) => index === 0 || part.get('number') !== parts[index - 1].get('number')
        || Number(part.get('from')) >= Number(parts[index - 1].get('from')));
};
// A session watched by a user and an assistant, each in their tab, whose server waits for ABSENCE.
const withAssistant = work => withPage({}, async page => {
    await page.watch();
    page.site.slowPage = { milliseconds: 20, page: { html: '<p>last page</p>', title: 'Last', url: 'https://app.example/', width: 800, height: 600, scrollY: 0 } };
    const assistant = await browser.newTab();
    await assistant.open(`${page.site.origin}${BASE}/view`);
    await assistant.run(`document.querySelector('#lyra-ra-form button').click()`);
    page.site.setState(active);
    const status = () => assistant.run(`document.getElementById('lyra-ra-status').textContent`);
    const sees = () => assistant.run(`(document.getElementById('lyra-ra-frame').getAttribute('srcdoc') ?? '').includes('last page') && document.getElementById('lyra-ra-frame').checkVisibility()`);
    const frameAddress = async () => (await assistant.call('Page.getFrameTree')).frameTree.childFrames?.[0].frame.url;
    check('a user and an assistant: their page is seen', await until(async () => await status() === 'watching Uma' && await sees(), LIMIT));
    page.site.absence = ABSENCE;
    await work(page, { sees, isOver: async () => await status() === 'ended' && !await sees() && await frameAddress() === 'about:blank' && await assistant.run(`document.getElementById('lyra-ra-info').textContent`) === '' });
    await assistant.close();
});
// A user whose link is slow. The waits for a page, 30 seconds then twice as long each time, are sixty times shorter here.
const withSlowSend = work => withPage({ apart: true, before: 'const later = setTimeout; window.setTimeout = (work, delay, ...values) => later(work, [30000, 60000, 120000, 240000].includes(delay) ? delay / 60 : delay, ...values);' }, async page => {
    page.site.slowSend = 1400;
    await page.watch();
    await work(page);
});
const silent = [
    withAssistant(async (page, { sees, isOver }) => {
        const sent = page.site.pages().length;
        await pause(3 * ABSENCE);
        check('a user who does nothing: the session goes on', await sees() && await page.says('Ada sees this page') && page.site.sent('present').length > 6);
        check('a user who does nothing: their page is not sent again', page.site.pages().length <= sent + 1);
        await page.tab.reload();
        await pause(2 * ABSENCE);
        check('a user who loads the page again: the session goes on', await sees() && await page.says('Ada sees this page'));
        await page.tab.call('Page.navigate', { url: 'about:blank' });
        check('a user who left the application: the assistant no longer sees the page', await until(isOver, 2 * ABSENCE));
    }),
    withAssistant(async (page, { sees, isOver }) => {
        check('a user who is there: their page is seen', await sees());
        await page.tab.close();
        check('a user who closed the tab: the assistant no longer sees the page', await until(isOver, 2 * ABSENCE));
    }),
    withAssistant(async (page, { isOver }) => {
        Object.assign(page.site.answers, { 'user-events': 401, snapshot: 401, present: 401 });
        check('a user signed out in place: told', await until(() => page.says('is lost'), ABSENCE));
        check('a user signed out in place: the assistant no longer sees the page', await until(isOver, 2 * ABSENCE));
        check('a user signed out in place: they are told it is over', await until(() => page.says('The assistance is over.')));
    }),
    withAssistant(async (page, { sees, isOver }) => {
        const other = await browser.newTab();
        await other.open(`${page.site.origin}/office/page`);
        check('a second tab of the application: it does not hold the session', await other.run(`document.getElementById('${BANNER}') === null`) && await sees());
        await page.tab.close();
        check('a second tab still open: the tab that is watched closed, the assistant no longer sees the page', await until(isOver, 2 * ABSENCE));
        await other.close();
    }),
    withAssistant(async (page, { sees, isOver }) => {
        await page.run(`window.other = window.open('/office/page'); 0`);
        check('a window the page opened: it has the banner too', await until(() => page.run(`(other.document.getElementById('${BANNER}')?.textContent ?? '').includes('Ada sees this page')`)));
        await page.run('other.close(); 0');
        await pause(2 * ABSENCE);
        check('a window the page opened, closed: the session goes on in the page', await sees() && await page.says('Ada sees this page'));
        await page.tab.close();
        check('a window the page opened, both closed: the assistant no longer sees the page', await until(isOver, 2 * ABSENCE));
    }),
    withPage({}, async page => {
        page.site.told = 1;
        await page.watch();
        Object.assign(page.site.answers, { 'user-events': 302, snapshot: 302, present: 302, stop: 302 });
        await page.tab.reload(); // the page a sign-out leads to
        await until(() => page.says('is lost'));
        await page.clickBanner();
        check('a user signed out, on another page: a stop is not told as done', await until(() => page.says('not stopped yet')) && !await page.says('is over'));
        check('a user signed out, on another page: told it is over once it has to be', await until(() => page.says('The assistance is over.'), 40000) && await page.run('sessionStorage.length') === 0);
    }),
    withPage({}, async page => {
        await page.watch();
        page.site.answers.stop = 500;
        await page.clickBanner();
        await until(() => page.says('not stopped yet'));
        const streams = page.site.sent('user-events').length;
        for (const stream of [...page.site.streams]) stream.destroy();
        await pause(ABSENCE);
        check('a stop the server does not confirm: nothing the page asks for keeps the session', page.site.sent('user-events').length === streams && page.site.streams.size === 0);
    }),
    ...[['a silent link', async page => { page.site.answers = { 'viewer-events': 'hang' }; }], ['a lost connection', async page => {
        page.site.answers = { 'viewer-events': 'cut' };
        for (const stream of [...page.site.streams]) stream.destroy();
    }]].map(([name, lose]) => withPage(FASTER, async page => {
        const status = () => page.run(`document.getElementById('lyra-ra-status').textContent`);
        const sees = () => page.run(`document.getElementById('lyra-ra-frame').checkVisibility() && document.getElementById('lyra-ra-info').checkVisibility()`);
        page.site.state = active;
        page.site.slowPage = { milliseconds: 20, page: { html: '<p>last page</p>', title: 'Last', url: 'https://app.example/', width: 800, height: 600, scrollY: 0 } };
        await page.tab.open(`${page.site.origin}${BASE}/view`);
        await page.run(`document.querySelector('#lyra-ra-form button').click()`);
        check(`assistant, ${name}: the page is seen before`, await until(async () => await status() === 'watching Uma' && await sees()));
        await lose(page);
        check(`assistant, ${name}: told, and the last page is put away`, await until(async () => await status() === 'disconnected' && !await sees(), LIMIT));
        page.site.answers = {};
        check(`assistant, ${name}: heard again, the page is back`, await until(async () => await status() === 'watching Uma' && await sees(), LIMIT));
    })),
    withPage({}, async page => {
        const status = () => page.run(`document.getElementById('lyra-ra-status').textContent`);
        page.site.state = active;
        await page.tab.open(`${page.site.origin}${BASE}/view`);
        await page.run(`document.querySelector('#lyra-ra-form button').click()`);
        await until(async () => await status() === 'watching Uma');
        page.site.state = { state: 'ended' }; // without a word on the stream
        check('assistant, a silent stream and a session that is over: told', await until(async () => await status() === 'ended', 6000));
    }),
    withPage(FASTER, async page => {
        const status = () => page.run(`document.getElementById('lyra-ra-status').textContent`);
        const sees = text => page.run(`document.getElementById('lyra-ra-frame').checkVisibility() && document.getElementById('lyra-ra-frame').srcdoc.includes('${text}')`);
        page.site.state = active;
        page.site.slowPage = { milliseconds: 5000, page: { html: '<p>slow</p>', title: 'Slow', url: 'https://app.example/', width: 800, height: 600, scrollY: 0 } };
        await page.tab.open(`${page.site.origin}${BASE}/view`);
        await page.run(`document.querySelector('#lyra-ra-form button').click()`);
        check('assistant, a page slower than the longest wait for an answer: shown in the end', await until(async () => await status() === 'watching Uma' && await sees('slow'), LIMIT));
        page.site.slowPage.page = { ...page.site.slowPage.page, html: '<p>slow, changed</p>' };
        for (const stream of [...page.site.streams]) stream.destroy();
        await pause(1000);
        for (const stream of [...page.site.streams]) stream.destroy();
        check('assistant, a page slower than the longest wait for an answer, while the stream is cut: shown in the end', await until(() => sees('changed'), LIMIT));
        check('assistant, a page slower than the longest wait for an answer: no part is asked for twice', eachPartOnce(page.site));
    }),
    ...[async page => {
        check('a page slow to leave: the user is told meanwhile', await until(() => page.says('could not be sent'), LIMIT));
        check('a page slow to leave: received in the end, at the third try', await until(() => page.site.shown === 1, LIMIT) && page.site.pages().length === 3);
        check('a page slow to leave: no longer told', await until(async () => await page.says('Ada sees this page') && !await page.says('could not be sent')));
        check('a page slow to leave: the next one leaves in one go', await page.changeIsSent(1500) && await until(() => page.site.shown === 2, LIMIT) && page.site.pages().length === 4);
    }, async page => {
        await until(() => page.site.pages().length === 3, LIMIT);
        await page.clickBanner();
        check('a page slow to leave, stopped meanwhile: over', await until(() => page.says('The assistance is over.')));
        await pause(3000);
        check('a page slow to leave, stopped meanwhile: it is given up, and no other leaves', page.site.shown === 0 && page.site.pages().length === 3);
    }].map(withSlowSend),
    ...[401, 403, 302].map(answer => withPage({}, async page => {
        const status = () => page.run(`document.getElementById('lyra-ra-status').textContent`);
        const sees = () => page.run(`document.getElementById('lyra-ra-frame').checkVisibility() && document.getElementById('lyra-ra-frame').srcdoc.includes('last page')`);
        page.site.state = active;
        page.site.slowPage = { milliseconds: 20, page: { html: '<p>last page</p>', title: 'Last', url: 'https://app.example/', width: 800, height: 600, scrollY: 0 } };
        await page.tab.open(`${page.site.origin}${BASE}/view`);
        await page.run(`document.querySelector('#lyra-ra-form button').click()`);
        check(`assistant, stream renewed then ${answer}: the page is seen before`, await until(async () => await status() === 'watching Uma' && await sees()));
        await page.run(`{ window.said = []; window.written = 0; window.hidden_ = 0;
            const frame = document.getElementById('lyra-ra-frame');
            new MutationObserver(records => { for (const { attributeName } of records) attributeName === 'srcdoc' ? written++ : hidden_ += frame.hidden; }).observe(frame, { attributes: true, attributeFilter: ['srcdoc', 'hidden'] });
            new MutationObserver(() => said.push(document.getElementById('lyra-ra-status').textContent)).observe(document.getElementById('lyra-ra-status'), { childList: true }); }`);
        for (let count = 2; count <= 4; count++) {
            page.site.renew();
            check(`assistant, stream renewed (${count}): opened again at once`, await until(() => page.site.sent('viewer-events').length === count && page.site.streams.size === 1, 1500));
            await pause(300);
        }
        check('assistant, stream renewed: the page does not blink', await page.run('written === 0 && hidden_ === 0') && await sees());
        check('assistant, stream renewed: nothing is said', await page.run(`said.every(text => text === 'watching Uma') && consoleErrors.length === 0`));
        page.site.slowPage.page = { ...page.site.slowPage.page, html: '<p>last page, changed</p>' };
        page.site.renew();
        check('assistant, stream renewed: a page that changed is shown', await until(() => page.run(`written === 1 && document.getElementById('lyra-ra-frame').srcdoc.includes('changed')`)));
        page.site.answers = { 'viewer-events': answer };
        page.site.renew();
        check(`assistant, rights lost (${answer}): told`, await until(async () => await status() === 'no access', LIMIT));
        check(`assistant, rights lost (${answer}): the last page is gone`, !await sees() && await page.run(`document.getElementById('lyra-ra-frame').srcdoc === '' && document.getElementById('lyra-ra-info').textContent === ''`));
        await pause(1500);
        check(`assistant, rights lost (${answer}): it stays so`, await status() === 'no access' && !await sees());
        page.site.answers = {};
        check(`assistant, rights given back (${answer}): the page is back`, await until(async () => await status() === 'watching Uma' && await sees(), LIMIT));
    })),
    withAssistant(async (page, { sees }) => {
        page.site.absence = 3 * ABSENCE;
        Object.assign(page.site.answers, { 'user-events': 'cut', snapshot: 'cut', present: 'cut' });
        for (const stream of [...page.site.streams].filter(({ ofUser }) => ofUser)) stream.destroy();
        await pause(ABSENCE);
        page.site.answers = {};
        check('a network cut much shorter than the absence: the session goes on', await until(() => [...page.site.streams].some(({ ofUser }) => ofUser), 2 * ABSENCE) && await sees());
        await pause(3 * ABSENCE);
        check('a network cut much shorter than the absence: and stays', await sees() && await page.says('Ada sees this page') && !await page.says('is lost'));
    }),
    withAssistant(async (page, { isOver }) => {
        page.site.answers.stop = 500;
        await page.clickBanner();
        await until(() => page.says('not stopped yet'));
        const asked = page.site.sent('present').length;
        check('a stop the server does not confirm: the session ends by itself', await until(isOver, 2 * ABSENCE) && page.site.sent('present').length === asked);
    }),
    ...['hang', 'stall'].map(answer => withPage({}, async page => {
        await page.tab.open(`${page.site.origin}/office/page`);
        page.site.answers.codes = answer;
        page.run('LyraRemoteAssistance.start().then(code => { window.given = code; })');
        check(`a code, ${answer}: told`, await until(() => page.says('No assistance code could be generated'), LIMIT) && await page.run('given === null'));
        page.site.answers = {};
        check(`a code, ${answer}: another one can be asked`, await Promise.race([page.run('LyraRemoteAssistance.start()'), pause(5000)]) === '123456');
    })),
    withPage({}, async page => {
        await page.watch();
        page.site.answers.stop = 'hang';
        await page.clickBanner();
        check('a stop without an answer: told', await until(() => page.says('not stopped yet'), LIMIT) && !await page.says('is over'));
        check('a stop without an answer: written', await page.run(`consoleErrors.some(text => text.includes('not stopped (TimeoutError)'))`));
        page.site.answers = {};
        // A tab in the background takes up to two seconds to ask again, longer on a busy computer.
        check('a stop without an answer: asked again until it is confirmed', await until(() => page.says('The assistance is over.'), LIMIT) && page.site.sent('stop').length === 2);
    }),
    withPage({}, async page => {
        await page.watch();
        page.site.answers.stop = 'hang';
        await page.clickBanner();
        await until(() => page.site.sent('stop').length > 0);
        await page.tab.reload();
        const sent = page.site.pages().length;
        check('a stop without an answer, page loaded again: told', await until(() => page.says('not stopped yet'), LIMIT));
        page.site.answers = {};
        check('a stop without an answer, page loaded again: confirmed, nothing sent', await until(() => page.says('The assistance is over.'), LIMIT) && page.site.pages().length === sent);
    }),
    withPage({}, async page => {
        await page.watch();
        page.site.answers['user-events'] = 'hang';
        for (const stream of [...page.site.streams]) stream.destroy();
        check('the state of the session without an answer: told', await until(() => page.run(`consoleErrors.some(text => text.includes('not received (TimeoutError)'))`), 3 * LIMIT));
        page.site.answers = {};
        check('the state of the session: asked again', await until(async () => !await page.says('is lost') && await page.says('Ada sees this page'), LIMIT));
    }),
    withPage({}, async page => {
        const status = () => page.run(`document.getElementById('lyra-ra-status').textContent`);
        const press = id => page.run(`document.querySelector('${id}').click()`);
        page.site.state = active;
        page.site.answers.redeem = 'hang';
        await page.tab.open(`${page.site.origin}${BASE}/view`);
        await press('#lyra-ra-form button');
        check('assistant, a code without an answer: told', await until(async () => await status() === 'failed', LIMIT));
        page.site.answers = { stop: 'hang' };
        await press('#lyra-ra-form button');
        await until(async () => await status() === 'watching Uma');
        await press('#lyra-ra-stop');
        // Said alone, then beside the state once the next question is answered.
        check('assistant, a stop without an answer: told', await until(async () => (await status()).endsWith('not stopped'), LIMIT));
        page.site.answers = { 'viewer-events': 'hang' };
        for (const stream of [...page.site.streams]) stream.destroy();
        check('assistant, the state of the session without an answer: told', await until(() => page.run(`consoleErrors.some(text => text.includes('not received (TimeoutError)'))`), 3 * LIMIT));
        page.site.answers = {};
        await until(async () => (await status()).startsWith('watching'), 2 * LIMIT);
        await press('#lyra-ra-stop');
        check('assistant, the stop once confirmed: over', await until(async () => await status() === 'ended'));
    }),
    withPage({}, async page => {
        const status = () => page.run(`document.getElementById('lyra-ra-status').textContent`);
        page.site.state = active;
        await page.tab.open(`${page.site.origin}${BASE}/view`);
        await page.run(`document.querySelector('#lyra-ra-form button').click()`);
        await until(async () => await status() === 'watching Uma');
        page.site.slowPage = { milliseconds: LIMIT, page: { html: '<p>heavy</p>', title: 'Heavy', url: 'https://app.example/', width: 800, height: 600, scrollY: 0 } };
        for (const stream of [...page.site.streams]) stream.destroy();
        const shows = text => page.run(`document.getElementById('lyra-ra-frame').srcdoc.includes('${text}')`);
        check('assistant, a page that takes more than ten seconds: shown', await until(() => shows('heavy'), 2 * LIMIT));
        check('assistant, a page that takes more than ten seconds: in one go, the one before on screen meanwhile', eachPartOnce(page.site) && await status() === 'watching Uma'
            && await page.run('consoleErrors.length === 0'));
        page.site.answers = { 'viewer-events': 'silent', 'viewer-page': false };
        for (const stream of [...page.site.streams]) stream.destroy();
        page.site.slowPage = { ...page.site.slowPage, milliseconds: 20, page: { ...page.site.slowPage.page, html: '<p>without a stream</p>' } };
        check('assistant, a stream that opens and stays silent: the page goes on', await until(() => shows('without a stream'), LIMIT) && await status() === 'watching Uma');
        page.site.answers = { 'viewer-events': 'silent' };
        check('assistant, a server that only opens answers: told', await until(async () => await status() === 'disconnected', 2 * LIMIT));
        page.site.answers = {};
        check('assistant, a server that only opens answers, then more: the page is back', await until(async () => await status() === 'watching Uma', LIMIT));
    }),
];
await Promise.all(silent);

// ---- a link that is slow ---- side by side as well
// An assistant whose page comes as slowPage says, over a clock that runs faster. shown() lists the pages they saw, in order.
const withSlowLink = (slowPage, work) => withPage({ apart: true, ...FASTER }, async page => {
    page.site.state = active;
    page.site.slowPage = { ...slowPage, page: { html: '<p>first</p>', title: 'Slow', url: 'https://app.example/', width: 800, height: 600, scrollY: 0 } };
    await page.tab.open(`${page.site.origin}${BASE}/view`);
    await page.run(`{ window.said = []; window.shown = [];
        const frame = document.getElementById('lyra-ra-frame');
        const look = () => { const text = /<p>(.*)<\\/p>/.exec(frame.srcdoc)?.[1]; if (text && !frame.hidden && shown.at(-1) !== text) shown.push(text); };
        new MutationObserver(look).observe(frame, { attributes: true, attributeFilter: ['srcdoc', 'hidden'] });
        const status = document.getElementById('lyra-ra-status');
        new MutationObserver(() => said.push(status.textContent)).observe(status, { childList: true });
        document.querySelector('#lyra-ra-form button').click(); }`);
    await until(() => page.site.sent('viewer-events').length > 0);
    await work(page, {
        status: () => page.run(`document.getElementById('lyra-ra-status').textContent`),
        said: () => page.run('said'),
        shown: () => page.run('shown'),
        sees: () => page.run(`document.getElementById('lyra-ra-frame').checkVisibility() && document.getElementById('lyra-ra-frame').srcdoc !== ''`),
    });
});
await Promise.all([
    withSlowSend(async page => {
        await until(() => page.site.shown === 1, LIMIT);
        page.site.slowSend = 50;
        check('a link that is fast again: the page leaves in one go', await page.changeIsSent(1500) && await until(() => page.site.shown === 2) && page.site.pages().length === 4);
        page.site.slowSend = 1400;
        await page.changeIsSent(1500);
        check('a link that is fast, then slow: the first wait is the shortest again', await until(() => page.site.shown === 3, LIMIT) && page.site.pages().length === 7);
    }),
    ...[['no access', page => { page.site.answers = { 'viewer-events': 401 }; }], ['no access', page => { page.site.answers = { 'viewer-events': 302 }; }],
        ['ended', page => { page.site.setState({ state: 'ended' }); }]].map(([told, leave], index) => withSlowLink({ milliseconds: 5000 }, async (page, { status, shown }) => {
        const name = `assistant, a page still arriving, ${['signed out (401)', 'signed out (302)', 'stopped by the user'][index]}`;
        await pause(1000);
        const nothingYet = await status() === 'waiting';
        await leave(page);
        check(`${name}: told before it is there`, await until(async () => await status() === told, 3000) && nothingYet);
        await pause(6000);
        check(`${name}: it never shows`, (await shown()).length === 0 && await status() === told);
    })),
    withSlowLink({ milliseconds: 5000 }, async (page, { said, shown }) => {
        check('assistant, a page still arriving, nobody leaves: shown', await until(async () => (await shown()).includes('first'), LIMIT));
        check('assistant, a page still arriving, nobody leaves: no part twice, and the link is not said lost',
            eachPartOnce(page.site) && page.site.sent('viewer-events').length === 1 && !(await said()).includes('disconnected'));
    }),
    // What was asked before the stop is answered after it, the last part included.
    withSlowLink({ milliseconds: 1000, whole: site => { site.state = { state: 'ended' }; } }, async (page, { status, shown }) => {
        check('assistant, a stop while the last part is on its way: told', await until(async () => await status() === 'ended', LIMIT));
        await pause(1000);
        check('assistant, a stop while the last part is on its way: that page never shows', (await shown()).length === 0);
    }),
    withSlowLink({ milliseconds: 700 }, async (page, { status, shown }) => {
        let count = 0;
        const changing = setInterval(() => {
            page.site.slowPage.page = { ...page.site.slowPage.page, html: `<p>page ${++count}</p>` };
            page.site.state.state === 'active' && page.site.setState(active);
        }, 100);
        const numbers = async () => (await shown()).map(text => Number(text.replace('page ', '')) || 0);
        check('assistant, a page that changes faster than its link: seen all the same', await until(async () => (await shown()).length > 3, LIMIT));
        const seen = await numbers();
        check('assistant, a page that changes faster than its link: always a newer one, those in between are dropped', seen.every((number, index) => index === 0 || number > seen[index - 1] + 1));
        page.site.setState({ state: 'ended' });
        check('assistant, a page that changes faster than its link, stopped by the user: told', await until(async () => await status() === 'ended', 3000));
        const last = (await shown()).length;
        await pause(3000);
        clearInterval(changing);
        check('assistant, a page that changes faster than its link, stopped by the user: no other one shows', (await shown()).length === last && await status() === 'ended');
    }),
    withSlowLink({ milliseconds: 1000, stuck: 1 }, async (page, { status, shown }) => {
        check('assistant, a part that never comes: asked again, and the page is there', await until(async () => (await shown()).includes('first') && await status() === 'watching Uma', 2 * LIMIT));
        check('assistant, a part that never comes: the page is not started again', eachPartOnce(page.site) && page.site.sent('viewer-events').length === 1);
    }),
    withSlowLink({ milliseconds: 20 }, async (page, { status, sees }) => {
        check('assistant, questions: the page is seen before', await until(async () => await status() === 'watching Uma' && await sees()));
        const asked = page.site.sent('viewer-page').length;
        await pause(3500);
        check('assistant, questions: nothing changes while they are answered', await status() === 'watching Uma' && await sees() && page.site.sent('viewer-page').length > asked + 2);
        const streams = page.site.sent('viewer-events').length;
        page.site.answers = { 'viewer-page': 'hang' };
        const noise = setInterval(() => page.site.setState(active), 300); // the stream goes on
        check('assistant, questions without an answer: told, and the last page is put away', await until(async () => await status() === 'disconnected' && !await sees(), 4000));
        await pause(700);
        check('assistant, questions without an answer: what the stream says does not bring it back', await status() === 'disconnected' && !await sees());
        page.site.answers = {};
        check('assistant, questions answered again: the page is back, by the same stream', await until(async () => await status() === 'watching Uma' && await sees(), LIMIT) && page.site.sent('viewer-events').length === streams);
        page.site.answers = { 'viewer-page': 403, 'viewer-events': 403 };
        check('assistant, a question that is refused: told, and the last page is gone', await until(async () => await status() === 'no access', 3000) && await page.run(`document.getElementById('lyra-ra-frame').srcdoc === ''`));
        clearInterval(noise);
    }),
    // A server older than this script, which does not know its questions.
    withSlowLink({ milliseconds: 20 }, async (page, { status, sees }) => {
        await until(sees);
        page.site.answers = { 'viewer-page': 404 };
        check('assistant, a server that does not know the questions: no page stays', await until(async () => await status() === 'ended' && !await sees(), 3000));
    }),
]);

await browser.close();

// ---- the profile of the browser ---- whatever ends the tests, none stays
{
    const temp = mkdtempSync(join(tmpdir(), 'lyra-profiles-'));
    const open = (then, env = {}) => {
        const script = `import(${JSON.stringify(new URL('./chromium.mjs', import.meta.url).href)}).then(({ openBrowser }) => openBrowser()).then(async browser => { ${then} })`;
        return spawn(process.execPath, ['-e', script], { env: { ...process.env, TEMP: temp, TMP: temp, TMPDIR: temp, ...env }, stdio: ['ignore', 'pipe', 'ignore'] });
    };
    // The exit code, none for a process that has to be stopped because it does not end.
    const ended = child => new Promise(resolve => {
        const limit = setTimeout(() => { child.kill('SIGKILL'); resolve(null); }, 30000);
        child.once('exit', code => { clearTimeout(limit); resolve(code); });
    });
    const profiles = () => readdirSync(temp).filter(name => name.startsWith('lyra-browser-'));
    // Windows gives a new process the ProgramFiles that ProgramW6432 names.
    const NONE = { BROWSER_PATH: '', PATH: '', ProgramFiles: '', ProgramW6432: '', 'ProgramFiles(x86)': '', LOCALAPPDATA: '' };
    for (const [name, then, env] of [
        ...(process.platform === 'darwin' ? [] : [['no browser', '', NONE]]),
        ['a wrong path', '', { BROWSER_PATH: join(temp, 'none.exe') }],
        ['an uncaught error', `throw new Error('uncaught')`],
    ]) {
        check(`${name}: a failure, and no profile left`, await ended(open(then, env)) > 0 && profiles().length === 0);
    }
    const killed = open(`await browser.newTab(); console.log('open'); setInterval(() => {}, 1000)`);
    await new Promise(resolve => killed.stdout.once('data', resolve));
    killed.kill('SIGKILL');
    await ended(killed);
    const left = profiles();
    check('tests that were killed: the next run removes their profile', left.length === 1
        && await until(async () => await ended(open('await browser.close()')) === 0 && !profiles().includes(left[0]), 15000) && profiles().length === 0);
    rmSync(temp, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 });
}
finish();
