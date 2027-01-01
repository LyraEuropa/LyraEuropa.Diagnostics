// SPDX-License-Identifier: EUPL-1.2
// What the banner of remote assistance says to the user, in English or in French. The server sends this file, banner.js,
// memory.js, patience.js and client.js as one script, this one first, inside one block: none is a script of its own.
const assistanceTexts = english => (english ? {
    code: 'Your assistance code: {0} (valid until {1}). Give it only to the person assisting you.',
    waiting: 'An assistance code is waiting to be entered.',
    resuming: 'An assistance session is open: connecting again.',
    watched: '{0} sees this page, read-only.',
    cancel: 'Cancel',
    stop: 'Stop the assistance',
    retry: 'Try again',
    close: 'Close',
    ended: 'The assistance is over.',
    tooMany: 'Too many codes generated: try again later.',
    failed: 'No assistance code could be generated.',
    pageTooLarge: 'This page is too large to be shown: the person assisting you does not see its latest state.',
    covered: 'The page hides this banner or its button: this page is not sent until you can use them again.',
    pageNotSent: 'This page could not be sent: the person assisting you does not see its latest state.',
    disconnected: 'The connection to the assistance is lost: trying again.',
    notStopped: 'The assistance is not stopped yet: the server did not confirm it. This page is no longer sent, but the last one sent may still be visible. Trying again.',
} : {
    code: "Votre code d'assistance : {0} (valable jusqu'à {1}). Ne le donnez qu'à la personne qui vous assiste.",
    waiting: "Un code d'assistance attend d'être saisi.",
    resuming: "Une session d'assistance est ouverte : reconnexion en cours.",
    watched: '{0} voit cette page, en lecture seule.',
    cancel: 'Annuler',
    stop: "Arrêter l'assistance",
    retry: 'Réessayer',
    close: 'Fermer',
    ended: "L'assistance est terminée.",
    tooMany: 'Trop de codes générés : réessayez plus tard.',
    failed: "Aucun code d'assistance n'a pu être généré.",
    pageTooLarge: "Cette page est trop grande pour être montrée : la personne qui vous assiste ne voit pas son dernier état.",
    covered: "La page cache cette bannière ou son bouton : elle n'est pas envoyée tant que vous ne pouvez pas de nouveau les utiliser.",
    pageNotSent: "Cette page n'a pas pu être envoyée : la personne qui vous assiste ne voit pas son dernier état.",
    disconnected: "La connexion avec l'assistance est perdue : nouvel essai en cours.",
    notStopped: "L'assistance n'est pas encore arrêtée : le serveur ne l'a pas confirmé. Cette page n'est plus envoyée, mais la dernière envoyée est peut-être encore visible. Nouvel essai en cours.",
});

// Puts values in the places {0}, {1}... of a text.
const formatAssistanceText = (text, ...values) =>
    values.reduce((result, value, index) => result.replace(`{${index}}`, () => value), text);
