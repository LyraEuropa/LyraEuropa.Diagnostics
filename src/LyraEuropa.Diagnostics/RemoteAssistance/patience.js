// SPDX-License-Identifier: EUPL-1.2
// How long the user's side of remote assistance waits. The server sends texts.js, banner.js, memory.js, this file and
// client.js as one script, inside one block: none is a script of its own.

// Before it tries again: 1, 2, 4, 8 then 10 seconds.
const assistanceRetryDelay = failures => Math.min(1000 * 2 ** (failures - 1), 10000);

// For a page to reach the server: twice as long after each try that was too short, up to four minutes. The page starts again
// from the beginning each time, and would never arrive over a link that is too slow for it. Back to the start once a page
// arrived within it: the link is fast again.
const createSendPatience = () => {
    'use strict';

    const SHORTEST = 30000;
    const LONGEST = 240000;
    let limit = SHORTEST;

    return {
        // Gives request, an AbortController, up when it takes too long. To be told once it is over, and once its page arrived.
        watch(request) {
            let slow = false;
            const late = setTimeout(() => { slow = true; }, SHORTEST);
            const tooLate = setTimeout(() => {
                limit = Math.min(2 * limit, LONGEST);
                request.abort();
            }, limit);
            return {
                over() {
                    clearTimeout(late);
                    clearTimeout(tooLate);
                },
                arrived() {
                    limit = slow ? limit : SHORTEST;
                },
            };
        },
    };
};
