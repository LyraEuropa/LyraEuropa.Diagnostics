// SPDX-License-Identifier: EUPL-1.2
// The banner of remote assistance, on the user's page. The server sends texts.js, this file, memory.js, patience.js and
// client.js as one script, in that order, inside one block: none is a script of its own. The banner is kept where the user can press its
// button: over modal dialogs, popovers, an element in full screen and whatever a style sheet does to it. One press is
// enough to stop, even while the page takes the banner away again and again: a click only exists when the button is
// still there at the release, so the press itself counts.
const createAssistanceBanner = (() => {
    'use strict';

    const CHECK_INTERVAL = 1000;
    // Between two checks at that interval, how often the page's own changes may bring the banner back at once.
    const MAX_RESTORES = 20;
    const TOUR_INTERVAL = 10000;
    // A button smaller than this, in pixels, cannot be pressed.
    const MIN_BUTTON = 10;
    // How long the next frame is waited for: a tab in the background draws none.
    const FRAME_TIMEOUT = 250;
    // How long a press still counts where the user could press the button before: the banner may be gone meanwhile, or the
    // button moved by a text that came or went.
    const PRESS_MEMORY = 2000;
    const MODAL = CSS.supports('selector(:modal)') ? 'dialog:modal' : 'dialog[open]';
    // What a style sheet of the page cannot take away, even with !important.
    const SHOWN = 'visibility:visible!important;opacity:1!important;pointer-events:auto!important;filter:none!important;'
        + 'clip-path:none!important;mask:none!important;mix-blend-mode:normal!important;content-visibility:visible!important;';
    const STYLES = {
        element: 'position:fixed;top:0px;left:0px;right:0px;bottom:auto;width:auto;height:auto;max-width:none;'
            + 'max-height:100%;margin:0;overflow:auto;z-index:2147483647;display:flex!important;flex-wrap:wrap;'
            + 'gap:1rem;align-items:center;justify-content:center;padding:.5rem 1rem;box-sizing:border-box;'
            + `background:#fff4ce;color:#1f1f1f;border:2px solid #8a6d00;font:inherit;${SHOWN}`,
        message: `display:inline!important;${SHOWN}`,
        problem: SHOWN,
        // In a window too small for the whole banner, the texts scroll and the button stays.
        button: `position:sticky;top:0px;bottom:0px;display:inline-block!important;${SHOWN}`,
    };
    const ATTRIBUTES = { element: ['id', 'role', 'aria-live', 'popover', 'style'], message: ['style'], problem: ['style'], button: ['type', 'style'] };

    // changed: called when the page changes while the banner is watched, and when the user can press its button again, or no
    // longer.
    return (id, changed) => {
        let shown = null;
        let banner = null;
        let problem = '';
        let usable = false;
        let raised = false;
        let observer = null;
        let checkTimer = 0;
        let restores = 0;
        let toured = [];
        let nextTour = 0;
        // Where the button was when the user could press it, and until when, for PRESS_MEMORY.
        let places = [];
        let looking = false;
        // Whether the user put the keyboard focus on the button and has not moved it since; the page may have, by taking the
        // banner away or by giving the focus to an element of its own, a dialog for example: when it last did that.
        let held = false;
        let takenAt = 0;
        // The kind of the press that already acted: what follows from it is dropped.
        let acted = '';

        // Puts back the styles of the banner and drops what the page added to it (inert, hidden, a class). A full frame and a
        // solid background, set through the style object so a host's content security policy cannot hide it; the host may
        // restyle it with #lyra-remote-assistance-banner.
        function dressBanner() {
            for (const [part, own] of Object.entries(ATTRIBUTES)) {
                for (const { name } of Array.from(banner[part].attributes)) {
                    if (!own.includes(name)) {
                        banner[part].removeAttribute(name);
                    }
                }
                banner[part].style.cssText = STYLES[part];
            }
            showProblem();
        }

        function createBanner() {
            const element = document.createElement('div');
            element.id = id;
            element.setAttribute('role', 'status');
            element.setAttribute('aria-live', 'polite');
            const message = document.createElement('span');
            const problem = document.createElement('strong');
            const button = document.createElement('button');
            button.type = 'button';
            element.append(message, problem, button);
            banner = { element, message, problem, button };
            dressBanner();
        }

        function setText(element, text) {
            if (element.textContent !== text) {
                element.textContent = text;
            }
        }

        function showProblem() {
            setText(banner.problem, problem);
            const display = problem ? 'inline' : 'none';
            if (banner.problem.style.getPropertyValue('display') !== display) {
                banner.problem.style.setProperty('display', display, 'important');
            }
        }

        // Changes the banner without taking that change for one of the page's.
        function quietly(change) {
            const pending = observer ? observer.takeRecords().length : 0;
            try {
                return change();
            } finally {
                if (observer) {
                    observer.takeRecords();
                }
                if (pending > 0) {
                    changed();
                }
            }
        }

        // The elements the banner may have to be in to be usable: a modal dialog disables everything outside it (the last one
        // opened wins, which the document does not tell), and a browser without popovers shows nothing over an element in full
        // screen. Those in an open shadow root count.
        function hosts() {
            const modals = [];
            const collect = root => {
                modals.push(...root.querySelectorAll(MODAL));
                for (const element of root.querySelectorAll('*')) {
                    if (element.shadowRoot) {
                        collect(element.shadowRoot);
                    }
                }
            };
            collect(document);
            let screen = document.fullscreenElement;
            while (screen && screen.shadowRoot && screen.shadowRoot.fullscreenElement) {
                screen = screen.shadowRoot.fullscreenElement;
            }
            return [...modals.reverse(), screen, document.body, document.documentElement].filter(Boolean);
        }

        // Puts the banner on top of everything the page shows, dialogs, popovers and full screen included: a popover shown last
        // is above the others, whatever their z-index, and does not move with the element it is in. It takes no focus.
        function raise() {
            raised = true;
            const { element } = banner;
            if (typeof element.showPopover !== 'function' || !element.isConnected) {
                return;
            }
            if (element.getAttribute('popover') !== 'manual') {
                element.setAttribute('popover', 'manual');
            }
            if (element.matches(':popover-open')) {
                element.hidePopover();
            }
            element.showPopover();
        }

        function moveTo(host) {
            host.append(banner.element);
            raise();
        }

        // Makes the banner as it must be, and changes nothing when it already is: its button keeps the focus, and a press on it
        // is not lost. A page that rebuilds its body (an enhanced navigation, a framework re-render) may drop the banner, or
        // turn its element into one of the page's: a new one is made then. Tells whether it had to come back.
        function renderBanner() {
            const ours = banner && banner.element.id === id;
            if (ours && (!shown || ![banner.message, banner.problem, banner.button].every(part => part.parentNode === banner.element))) {
                banner.element.remove();
                banner = null;
            }
            if (!shown) {
                banner = null;
                return false;
            }
            if (!banner || !ours) {
                createBanner();
            }
            setText(banner.message, shown.message);
            showProblem();
            setText(banner.button, shown.action);
            if (banner.element.isConnected) {
                return false;
            }
            moveTo(hosts()[0]);
            return true;
        }

        // Keeps the banner in the part of the page the user sees: zoomed with the fingers, or moved by an on-screen keyboard,
        // it is not where the page is laid out.
        function followView() {
            const view = window.visualViewport;
            const moved = view && (view.scale > 1.01 || view.offsetTop > 1 || view.offsetLeft > 1);
            const pixels = value => `${Math.floor(value)}px`;
            const area = moved
                ? { top: pixels(view.offsetTop), left: pixels(view.offsetLeft), right: 'auto', width: pixels(view.width), 'max-height': pixels(view.height) }
                : { top: '0px', left: '0px', right: '0px', width: 'auto', 'max-height': '100%' };
            for (const [name, value] of Object.entries(area)) {
                if (banner.element.style.getPropertyValue(name) !== value) {
                    banner.element.style.setProperty(name, value);
                }
            }
        }

        function elementAt(x, y) {
            let found = document.elementFromPoint(x, y);
            while (found && found.shadowRoot) {
                const inner = found.shadowRoot.elementFromPoint(x, y);
                if (!inner || inner.getRootNode() !== found.shadowRoot) {
                    break;
                }
                found = inner;
            }
            return found;
        }

        // inert disables all that is inside, except a modal dialog, which only its own inert disables.
        function isInert(element) {
            for (let node = element; node; node = node.parentNode || node.host) {
                if (node.inert) {
                    return true;
                }
                if (node.nodeType === 1 && node.matches(MODAL)) {
                    return false;
                }
            }
            return false;
        }

        // Whether the user can press the banner's button now: nothing covers its middle, which is in the part of the page on
        // screen, and it is neither tiny, transparent nor disabled.
        function canBePressed() {
            const { element, button } = banner;
            const { left, top, width, height } = button.getBoundingClientRect();
            const x = left + width / 2;
            const y = top + height / 2;
            const view = window.visualViewport;
            return element.isConnected && width >= MIN_BUTTON && height >= MIN_BUTTON && !button.disabled
                && (!view || (x >= view.offsetLeft && x <= view.offsetLeft + view.width && y >= view.offsetTop && y <= view.offsetTop + view.height))
                && button.contains(elementAt(x, y)) && !isInert(button)
                && [element, button].every(part => Number(getComputedStyle(part).getPropertyValue('opacity')) === 1);
        }

        function recentPlaces() {
            return places.filter(({ at }) => Date.now() - at < PRESS_MEMORY);
        }

        // Remembers where the button is, if the user can press it: before a text moves it, and once the browser has drawn a
        // banner just placed. A place the page never lets be drawn is not one.
        function remember() {
            if (!shown || !banner || !canBePressed()) {
                return;
            }
            const { left, top, right, bottom } = banner.button.getBoundingClientRect();
            const others = recentPlaces().filter(place => place.left !== left || place.top !== top || place.right !== right);
            places = [...others, { left, top, right, bottom, at: Date.now() }];
        }

        function rememberOnceDrawn() {
            if (!looking) {
                looking = true;
                afterNextFrame(() => {
                    looking = false;
                    remember();
                });
            }
        }

        function wasThere({ clientX, clientY }) {
            return recentPlaces().some(({ left, top, right, bottom }) => clientX >= left && clientX <= right && clientY >= top && clientY <= bottom);
        }

        // Whether the banner is gone, or covered, while the user has just seen its button.
        function isJustGone() {
            return recentPlaces().length > 0 && !(banner && canBePressed());
        }

        function isOnButton(event) {
            return !!banner && event.composedPath().includes(banner.button);
        }

        function isFocusFree() {
            return [null, document.body, document.documentElement].includes(document.activeElement);
        }

        function isStillHeld() {
            return held && (!takenAt || Date.now() - takenAt < PRESS_MEMORY);
        }

        function isAimed(event) {
            if (event.type === 'pointerdown') {
                return event.isPrimary && event.button === 0 && (isOnButton(event) || wasThere(event));
            }
            return event.type === 'keydown' && isPressKey(event) && (isOnButton(event) || (isStillHeld() && (takenAt > 0 || isJustGone())));
        }

        function isPressKey({ key }) {
            return key === 'Enter' || key === ' ';
        }

        // The rest of a press that already acted: its click, or the key held down then released.
        function isRestOfPress(event) {
            return acted === 'pointerdown' ? event.type === 'click' && event.detail > 0
                : acted === 'keydown' && isPressKey(event) && (event.type === 'keyup' || event.repeat);
        }

        function drop(event) {
            event.preventDefault();
            event.stopImmediatePropagation();
        }

        // Listened to on the window, before anything in the page. An action that is always safe, a stop, is done by the press
        // itself, and that press does nothing else: not in the page under a banner that is gone, nor on what the button has
        // become when it is released. Only the user's own press counts so; any other action, and what a script or an
        // assistive technology does, goes through a click.
        function onPress(event) {
            if (isRestOfPress(event)) {
                drop(event);
                if (event.type !== 'keydown') {
                    acted = '';
                }
                return;
            }
            if (event.type === 'click') {
                if (shown && isOnButton(event)) {
                    shown.onAction();
                }
                return;
            }
            if (!event.isTrusted || event.type === 'keyup') {
                return;
            }
            acted = '';
            if (shown && shown.atOnce && isAimed(event)) {
                acted = event.type;
                drop(event);
                shown.onAction();
            } else if (event.type === 'keydown' ? !isPressKey(event) : !isOnButton(event)) {
                held = false;
            }
        }

        // The button keeps the focus through a removal, and gets it back when the element the page gave it to goes at once. It
        // is lost when it leaves a button that can still be pressed for nothing else. Known once the page's own work is done.
        function onFocus(event) {
            if (event.type === 'focusin') {
                const back = isOnButton(event);
                held = held || back;
                takenAt = back ? 0 : Date.now();
            } else if (held && isOnButton(event)) {
                queueMicrotask(() => {
                    if (banner && isFocusFree() && canBePressed()) {
                        held = false;
                    }
                });
            }
        }

        for (const name of ['pointerdown', 'keydown', 'keyup', 'click']) {
            window.addEventListener(name, onPress, true);
        }
        for (const name of ['focusin', 'focusout']) {
            window.addEventListener(name, onFocus, true);
        }

        // Brings the banner back where its button can be pressed: as it is, then on top of the page, then inside each element
        // that may disable or cover the rest. All in one go, before the browser draws anything. When nothing works, the
        // elements are tried again only once they changed, or after TOUR_INTERVAL.
        function bringBack() {
            if (canBePressed()) {
                return true;
            }
            dressBanner();
            followView();
            raise();
            if (canBePressed()) {
                return true;
            }
            const candidates = hosts();
            const same = candidates.length === toured.length && candidates.every((host, index) => host === toured[index]);
            if (same && Date.now() < nextTour) {
                return false;
            }
            const home = banner.element.parentNode;
            for (const host of candidates) {
                moveTo(host);
                if (canBePressed()) {
                    return true;
                }
            }
            moveTo(candidates.includes(home) ? home : candidates[0]);
            toured = candidates;
            nextTour = Date.now() + TOUR_INTERVAL;
            return false;
        }

        // Shows the banner and tells whether the user can press its button.
        function placeBanner() {
            const before = usable;
            usable = !!shown && quietly(() => {
                renderBanner();
                followView();
                const { element, button } = banner;
                held = isStillHeld() || element.getRootNode().activeElement === button;
                const back = bringBack();
                if (back) {
                    toured = [];
                }
                if (held && isFocusFree()) {
                    button.focus({ preventScroll: true });
                }
                return back;
            });
            rememberOnceDrawn();
            if (usable !== before) {
                changed();
            }
            return usable;
        }

        // Runs work in a task that follows the next frame: whatever the page does in that frame, before or after, is done.
        function afterNextFrame(work) {
            let timeout = 0;
            const frame = requestAnimationFrame(() => {
                clearTimeout(timeout);
                setTimeout(work);
            });
            timeout = setTimeout(() => {
                cancelAnimationFrame(frame);
                work();
            }, FRAME_TIMEOUT);
        }

        // Shows the banner and tells done whether the user can press its button. When it had to be brought back since the last
        // time, now or by a change of the page, that is not known yet: the page may take it away again before anything is
        // drawn. It must then still be there, by itself, after each of the next two frames: a page that waits for a frame once
        // the banner is back acts in the second one. A second try is for a layer that has just opened.
        function confirmBanner(done, tries = 2) {
            const placed = placeBanner();
            if (!placed || !raised) {
                done(placed);
                return;
            }
            raised = false;
            const isStill = () => banner && !raised && canBePressed();
            const conclude = () => {
                if (isStill()) {
                    done(true);
                } else if (tries > 1) {
                    confirmBanner(done, tries - 1);
                } else {
                    usable = false;
                    done(false);
                }
            };
            afterNextFrame(() => (isStill() ? afterNextFrame(conclude) : conclude()));
        }

        // The page changed: the banner is brought back at once when it is gone, altered or behind a dialog; anything else that
        // covers it is found before the next page is sent. A page that fights for the same place is answered at most
        // MAX_RESTORES times between two checks.
        function onChange(records) {
            if (restores < MAX_RESTORES && (quietly(renderBanner) || records.some(({ type, target }) => type === 'attributes'
                && (target.tagName === 'DIALOG' || target === banner.element || target === banner.button)))) {
                restores++;
                placeBanner();
            }
            changed();
        }

        // A popover, a dialog or an element in full screen opened or closed: the last one opened is above the banner.
        function onLayer(event) {
            if ((banner && event.target === banner.element) || restores >= MAX_RESTORES) {
                return;
            }
            restores++;
            if (event.type === 'fullscreenchange' || event.newState === 'open') {
                quietly(() => banner && raise());
            }
            placeBanner();
            changed();
        }

        // What covers or frees the banner without changing the document (a scroll, a style sheet, a popover in a shadow root)
        // is seen here at the latest.
        function checkBanner() {
            restores = 0;
            remember();
            placeBanner();
        }

        return {
            // atOnce: the action is done as soon as the button is pressed, without waiting for the release. Only for one that
            // is safe when pressed by accident.
            show(message, action, onAction, atOnce = false) {
                remember();
                shown = { message, action, onAction, atOnce };
                placeBanner();
            },
            hide() {
                shown = null;
                places = [];
                held = false;
                quietly(renderBanner);
            },
            // Says a failure next to the message; an empty text says none.
            tell(text) {
                remember();
                problem = text;
                rememberOnceDrawn();
                quietly(renderBanner);
            },
            confirm: confirmBanner,
            // From here to unwatch(), the banner comes back whenever the page drops, hides or covers it.
            watch() {
                for (const name of ['toggle', 'fullscreenchange']) {
                    window.addEventListener(name, onLayer, true);
                }
                checkTimer = setInterval(checkBanner, CHECK_INTERVAL);
                observer = new MutationObserver(onChange);
                observer.observe(document.documentElement, { subtree: true, childList: true, attributes: true, characterData: true });
            },
            unwatch() {
                clearInterval(checkTimer);
                for (const name of ['toggle', 'fullscreenchange']) {
                    window.removeEventListener(name, onLayer, true);
                }
                if (observer) {
                    observer.disconnect();
                    observer = null;
                }
            },
        };
    };
})();
