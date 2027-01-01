// SPDX-License-Identifier: EUPL-1.2
// What a tab keeps of its assistance session over a page load, in its session storage. The server sends texts.js, banner.js,
// this file, patience.js and client.js as one script, inside one block: none is a script of its own.
// The storage belongs to the page, which may fill it, and to the browser, which may refuse it: nothing here ever throws. What
// matters most is that a session the user stopped is never found again as one that goes on: it is removed first, and the
// stop is written in its place.
const createAssistanceMemory = () => {
    'use strict';

    const SESSION = 'lyra-remote-assistance-session';
    // The session the user asked to stop while the server had not confirmed it: a page load tries again, never resumes it.
    // Its name is shorter than SESSION's: the place the session leaves in a full storage is always enough for it.
    const STOPPED = 'lyra-remote-assistance-stop';
    // How long the server lets a session outlive its user, in milliseconds, for the page a sign-out leads to.
    const ABSENCE = 'lyra-remote-assistance-absence';
    const told = new Set();

    // What fails is written to the console, once: the storage is asked again at every try of a stop.
    function attempt(work, failure) {
        try {
            return work();
        } catch (error) {
            if (!told.has(failure)) {
                told.add(failure);
                console.error(`Remote assistance: ${failure} (${error.name})`);
            }
            return null;
        }
    }

    const REFUSED = 'the storage of this tab is refused, a session is not found again after a page load';
    // Taken once: the page may put something else in its place later.
    const storage = attempt(() => sessionStorage, REFUSED);
    const read = name => attempt(() => storage.getItem(name), REFUSED);
    const write = (name, value, failure) => attempt(() => storage.setItem(name, value), failure);
    const remove = name => attempt(() => storage.removeItem(name), 'the storage of this tab cannot be cleared of a session');

    return {
        // The session of this tab, stopped or not; null when there is none.
        session: () => read(STOPPED) ?? read(SESSION),
        // Also when another page of this tab stopped it: a frame of the same origin shares the storage.
        isStopped: session => read(STOPPED) === session,
        absence: () => Number(read(ABSENCE)),
        keepSession(session, absence) {
            write(SESSION, session, 'the session is not kept over a page load');
            if (absence > 0) {
                write(ABSENCE, absence, 'a page opened after a sign-out will not know when the session is over');
            }
        },
        keepStop(session) {
            remove(SESSION);
            write(STOPPED, session, 'the stop is not kept over a page load: the next page sends nothing but does not ask for the stop again, the server ends the session by itself');
        },
        forget: () => [SESSION, STOPPED, ABSENCE].forEach(remove),
    };
};
