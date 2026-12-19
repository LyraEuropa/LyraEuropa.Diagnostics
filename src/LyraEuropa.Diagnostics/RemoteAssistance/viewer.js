// SPDX-License-Identifier: EUPL-1.2
// The assistant's side of remote assistance: enters the code the user gave, then shows the user's page, read-only,
// in a frame sandboxed without any permission. Nothing typed or clicked here ever reaches the user's page: the only
// request after the code is the stop.
(() => {
    'use strict';

    const body = document.body;
    const base = body.dataset.lyraRemoteAssistance;
    const form = document.getElementById('lyra-ra-form');
    const input = document.getElementById('lyra-ra-code');
    const status = document.getElementById('lyra-ra-status');
    const section = document.getElementById('lyra-ra-session');
    const info = document.getElementById('lyra-ra-info');
    const frame = document.getElementById('lyra-ra-frame');
    const stopButton = document.getElementById('lyra-ra-stop');
    const headers = { 'Content-Type': 'application/json', 'X-Lyra-Remote-Assistance': '1' };
    let session = null;
    let events = null;

    function text(name, ...values) {
        return values.reduce((result, value, index) => result.replace(`{${index}}`, value), body.dataset[name] || '');
    }

    function end() {
        if (events) {
            events.close();
            events = null;
        }
        session = null;
        frame.removeAttribute('srcdoc');
        section.hidden = true;
        form.hidden = false;
        status.textContent = text('textEnded');
    }

    function showPage(page) {
        frame.style.width = `${page.width}px`;
        frame.style.height = `${page.height}px`;
        frame.srcdoc = page.html;
        info.textContent = `${page.title} (${page.url}), ↓ ${page.scrollY}px`;
    }

    function showStatus(state) {
        if (state.state === 'ended') {
            end();
            return;
        }
        const until = state.expiresAt ? new Date(state.expiresAt).toLocaleTimeString() : '';
        status.textContent = text('textWatching', state.userName, until);
    }

    function listen() {
        events = new EventSource(`${base}/sessions/${encodeURIComponent(session)}/viewer-events`);
        events.addEventListener('page', event => showPage(JSON.parse(event.data)));
        events.addEventListener('status', event => showStatus(JSON.parse(event.data)));
        events.onerror = () => {
            if (events && events.readyState === EventSource.CLOSED) {
                end();
            }
        };
    }

    form.addEventListener('submit', async event => {
        event.preventDefault();
        const response = await fetch(`${base}/redeem`, {
            method: 'POST',
            headers,
            credentials: 'same-origin',
            body: JSON.stringify({ code: input.value.trim() }),
        });
        input.value = '';
        if (!response.ok) {
            status.textContent = text(response.status === 429 ? 'textRefused' : 'textInvalid');
            return;
        }
        const started = await response.json();
        session = started.sessionId;
        form.hidden = true;
        section.hidden = false;
        status.textContent = text('textWaiting');
        listen();
    });

    stopButton.addEventListener('click', async () => {
        if (!session) {
            return;
        }
        await fetch(`${base}/sessions/${encodeURIComponent(session)}/stop`, { method: 'POST', headers, credentials: 'same-origin' });
        end();
    });
})();
