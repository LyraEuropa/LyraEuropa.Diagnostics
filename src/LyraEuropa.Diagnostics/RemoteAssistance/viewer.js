// SPDX-License-Identifier: EUPL-1.2
// The assistant's side of remote assistance: enters the code the user gave, then shows the user's page, read-only,
// in a frame sandboxed without any permission. Nothing typed or clicked here ever reaches the user's page: after the code,
// the only requests are the stop, the stream that says when something changes, and the questions that bring the page.
//
// One question at a time, always the same: "I have that much of that page, what comes next?". The page comes in parts, each one
// asked for once the one before is there. However slow the link, and whatever keeps bytes on the way (HTTP/2, a proxy), no more
// than one part is ever on its way, and each answer says that the session runs and that the assistant may still watch.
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
    const PAGE_HEADER = 'X-Lyra-Remote-Assistance-Page';
    // How long a code, a stop or a question may stay without an answer.
    const ANSWER_TIMEOUT = 10000;
    // The server says something every 25 seconds at least: a stream silent for longer may be dead, and is opened again.
    const SILENCE_TIMEOUT = 60000;
    // How often the server is asked while no page is on its way. The stream only makes the next question come sooner.
    const ASK_PERIOD = 5000;
    // How long the page stays on screen after a question that was answered, from the moment it was asked: what the answer says
    // was true then, however long it took to come.
    const CONFIRMED_FOR = 15000;
    // The size of a part, in bytes: larger while the parts come fast, smaller when they do not, so that each takes a second or two.
    const FIRST_PART = 16384;
    const SMALLEST_PART = 4096;
    const LARGEST_PART = 262144;
    const FAST = 1000;
    const SLOW = 2500;
    let session = null;
    let events = null;
    let silenceTimer = 0;
    let confirmTimer = 0;
    // Whether the stream said something since the last question was asked, and what ends the wait before the next one.
    let news = false;
    let wake = () => {};
    // Whether the frame holds a page.
    let shown = false;
    let lastState = null;
    let notStopped = false;
    // Why nothing was confirmed since the last answer, for the console: a question that is still waiting, unless it failed.
    let lastCause = '';

    function text(name, ...values) {
        return values.reduce((result, value, index) => result.replace(`{${index}}`, value), body.dataset[name] || '');
    }

    function closeStream() {
        clearTimeout(silenceTimer);
        events?.close();
        events = null;
    }

    function forgetPage() {
        frame.removeAttribute('srcdoc');
        info.textContent = '';
        shown = false;
    }

    function end() {
        closeStream();
        clearTimeout(confirmTimer);
        session = null;
        lastState = null;
        forgetPage();
        showLastPage(true);
        section.hidden = true;
        form.hidden = false;
        status.textContent = text('textEnded');
    }

    function showLastPage(visible) {
        frame.hidden = !visible;
        info.hidden = !visible;
    }

    // The assistant is out of touch, or may no longer watch: the last page is put away until the server answers again.
    function lose(cause, name = 'textDisconnected') {
        clearTimeout(confirmTimer);
        fail(name, 'the page is not received', cause);
        showLastPage(false);
    }

    // The server answered a question asked at that moment: the session ran then, and the assistant could watch.
    function confirm(asked) {
        clearTimeout(confirmTimer);
        lastCause = 'TimeoutError';
        confirmTimer = setTimeout(() => lose(lastCause), asked + CONFIRMED_FOR - performance.now());
        if (frame.hidden) {
            showLastPage(true);
        }
        sayState();
    }

    function showPage(json) {
        const page = JSON.parse(json);
        frame.style.width = `${page.width}px`;
        frame.style.height = `${page.height}px`;
        // A page that only scrolled leaves the frame alone: it would blink.
        if (frame.srcdoc !== page.html) {
            frame.srcdoc = page.html;
        }
        info.textContent = `${page.title} (${page.url}), ↓ ${page.scrollY}px`;
        shown = true;
    }

    function sayState() {
        if (frame.hidden) {
            return; // said once the server answers again
        }
        const until = lastState.expiresAt ? new Date(lastState.expiresAt).toLocaleTimeString() : '';
        const watching = shown ? text('textWatching', lastState.userName, until) : text('textWaiting');
        const said = [watching, lastState.pageRefused ? text('textOutOfDate') : '', notStopped ? text('textNotStopped') : ''].filter(Boolean).join(' ');
        if (status.textContent !== said) {
            status.textContent = said;
        }
    }

    // Says a failure on the page and writes it to the console: cause is a status or an error's name.
    function fail(name, what, cause) {
        status.textContent = text(name);
        console.error(`Remote assistance: ${what} (${cause})`);
    }

    // Runs work with a signal that gives up in time, the reading of the answer included.
    async function answered(work) {
        const wait = new AbortController();
        const timeout = setTimeout(() => wait.abort(new DOMException('No answer in time.', 'TimeoutError')), ANSWER_TIMEOUT);
        try {
            return await work(wait.signal);
        } finally {
            clearTimeout(timeout);
        }
    }

    // A redirect (to a sign-in page) is never followed, its page would read as a success: the answer has the status 0.
    function request(path, options) {
        return fetch(`${base}${path}`, { headers, credentials: 'same-origin', redirect: 'manual', ...options });
    }

    function sessionPath(action) {
        return `/sessions/${encodeURIComponent(session)}/${action}`;
    }

    const pause = delay => new Promise(resolve => setTimeout(resolve, delay));

    // The stream says when something changed, so that the next question does not wait. The browser connects again by itself after a
    // cut; a stream that was closed or stays silent is opened again. None of it is told: the questions say whether the link is lost.
    function listen() {
        closeStream();
        const source = new EventSource(`${base}${sessionPath('viewer-events')}?paged`);
        events = source;
        const hear = () => {
            clearTimeout(silenceTimer);
            silenceTimer = setTimeout(listen, SILENCE_TIMEOUT);
        };
        hear();
        source.addEventListener('ping', hear);
        source.addEventListener('status', event => {
            hear();
            const state = JSON.parse(event.data);
            if (state.state === 'ended') {
                end();
                return;
            }
            lastState = state;
            sayState();
            news = true;
            wake();
        });
        // The server ends the stream every minute, so that the rights of the assistant are checked again: nothing is lost.
        source.addEventListener('renew', listen);
        source.onerror = () => {
            if (source === events && source.readyState === EventSource.CLOSED) {
                closeStream();
            }
        };
    }

    // What the server sends after the first received bytes of the page number: a part, or nothing newer. Confirmed: it says that the
    // session runs and that the assistant may watch.
    async function ask({ number, received }, size) {
        try {
            return await answered(async signal => {
                const response = await request(`${sessionPath('viewer-page')}?number=${number}&from=${received}&size=${size}`, { cache: 'no-store', signal });
                const page = response.status === 200 && response.headers.get(PAGE_HEADER);
                const [partOf, total] = page ? page.split(' ').map(Number) : [];
                return {
                    cause: response.status,
                    confirmed: response.status === 204 || !!page,
                    refused: response.type === 'opaqueredirect' || response.status === 401 || response.status === 403,
                    part: page ? new Uint8Array(await response.arrayBuffer()) : null,
                    partOf,
                    total,
                };
            });
        } catch (error) {
            return { cause: error.name, confirmed: false, refused: false, part: null };
        }
    }

    // What the assistant has, once a part is added to it: a part of another page starts that one.
    function add(page, { part, partOf, total }) {
        const { received, json, decoder } = partOf === page.number ? page : { received: 0, json: '', decoder: new TextDecoder() };
        return { number: partOf, received: received + part.length, total, json: json + decoder.decode(part, { stream: true }), decoder };
    }

    function nextSize(size, part, took) {
        if (took > SLOW) {
            return Math.max(size / 2, SMALLEST_PART);
        }
        return took < FAST && part.length === size ? Math.min(size * 2, LARGEST_PART) : size;
    }

    // Asks from the code to the end of the session. A page is only shown once a question asked after its last byte came is answered:
    // one that was on its way when the user stopped, or when the assistant lost their rights, never is. That question asks for a
    // single byte, so that its answer comes at once. Several questions in a row that fail wait longer and longer; what was received
    // of a page stays.
    async function follow(followed) {
        let page = { number: 0, received: 0, total: 0, json: '' };
        let size = FIRST_PART;
        let failures = 0;
        while (followed === session) {
            news = false;
            const whole = page.json !== '' && page.received === page.total;
            const asked = performance.now();
            const answer = await ask(page, whole ? 1 : size);
            const took = performance.now() - asked;
            if (followed !== session) {
                return;
            }
            if (answer.cause === 404) {
                end();
            } else if (answer.confirmed && took < CONFIRMED_FOR) {
                failures = 0;
                if (whole) {
                    showPage(page.json);
                    page = { ...page, json: '' };
                }
                confirm(asked);
                if (answer.part) {
                    page = add(page, answer);
                    size = whole ? size : nextSize(size, answer.part, took);
                } else {
                    await rest(ASK_PERIOD - took);
                }
            } else {
                size = SMALLEST_PART;
                lastCause = answer.cause;
                if (answer.refused) {
                    page = { number: 0, received: 0, total: 0, json: '' };
                    closeStream();
                    forgetPage();
                    lose(answer.cause, 'textNoAccess');
                }
                await pause(Math.min(1000 * 2 ** failures++, 10000));
            }
        }
    }

    // The wait before the next question, cut short by the stream. A stream that was closed is opened again here.
    async function rest(delay) {
        if (!events) {
            listen();
        }
        if (news) {
            return;
        }
        await Promise.race([pause(delay), new Promise(resolve => { wake = resolve; })]);
    }

    form.addEventListener('submit', async event => {
        event.preventDefault();
        let started;
        try {
            const { response, answer } = await answered(async signal => {
                const received = await request('/redeem', { method: 'POST', body: JSON.stringify({ code: input.value.trim() }), signal });
                return { response: received, answer: received.ok ? await received.json() : null };
            });
            if (response.status === 429 || response.status === 422 || response.status === 400) {
                input.value = '';
                status.textContent = text(response.status === 429 ? 'textRefused' : 'textInvalid');
                return;
            }
            if (!response.ok) {
                fail('textFailed', 'the code was not checked', response.status);
                return;
            }
            started = answer;
        } catch (error) {
            fail('textFailed', 'the code was not checked', error.name);
            return;
        }
        input.value = '';
        session = started.sessionId;
        lastState = started;
        notStopped = false;
        form.hidden = true;
        section.hidden = false;
        confirm(performance.now());
        listen();
        follow(session);
    });

    // The session is over once the server says so: until then the page stays, with its button.
    stopButton.addEventListener('click', async () => {
        const stopping = session;
        if (!stopping) {
            return;
        }
        let cause;
        try {
            cause = (await answered(signal => request(sessionPath('stop'), { method: 'POST', signal }))).status;
        } catch (error) {
            cause = error.name;
        }
        if (stopping !== session) {
            return;
        }
        if (cause === 204 || cause === 404) {
            end();
        } else {
            notStopped = true;
            fail('textNotStopped', 'the session was not stopped', cause);
        }
    });
})();
