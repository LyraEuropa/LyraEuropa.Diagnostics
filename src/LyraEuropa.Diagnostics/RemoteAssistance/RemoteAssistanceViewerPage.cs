// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>The texts of the assistant's page, in French (neutral) or English after the request culture.</summary>
internal sealed record RemoteAssistanceTexts(
    string Language,
    string Title,
    string CodeLabel,
    string Watch,
    string Stop,
    string FrameTitle,
    string Invalid,
    string Refused,
    string Watching,
    string Ended,
    string Waiting,
    string OutOfDate,
    string Failed,
    string Disconnected,
    string NotStopped,
    string NoAccess)
{
    private static readonly RemoteAssistanceTexts French = new(
        "fr",
        "Assistance à distance",
        "Code donné par l'utilisateur (6 chiffres)",
        "Voir la page",
        "Arrêter l'assistance",
        "Page de l'utilisateur, en lecture seule",
        "Code refusé : il est faux, expiré ou déjà utilisé.",
        "Trop de codes faux : réessayez plus tard.",
        "Vous voyez la page de {0} en lecture seule, jusqu'à {1}.",
        "L'assistance est terminée.",
        "En attente de la page de l'utilisateur.",
        "La dernière page de l'utilisateur n'a pas pu être affichée : ce que vous voyez n'est plus à jour.",
        "Le code n'a pas pu être vérifié : le serveur n'a pas répondu. Réessayez.",
        "La connexion est perdue, ce que vous voyez n'est plus à jour : nouvel essai en cours.",
        "L'assistance n'a pas pu être arrêtée : le serveur ne l'a pas confirmé. Réessayez.",
        "Vous n'avez plus accès à la page de l'utilisateur : vous êtes déconnecté, ou vous n'avez plus le droit d'assister. Nouvel essai en cours.");

    private static readonly RemoteAssistanceTexts English = new(
        "en",
        "Remote assistance",
        "Code given by the user (6 digits)",
        "See the page",
        "Stop assisting",
        "The user's page, read-only",
        "Code refused: it is wrong, expired or already used.",
        "Too many wrong codes: try again later.",
        "You see {0}'s page, read-only, until {1}.",
        "The assistance is over.",
        "Waiting for the user's page.",
        "The user's latest page could not be shown: what you see is out of date.",
        "The code could not be checked: the server did not answer. Try again.",
        "The connection is lost, what you see is out of date: trying again.",
        "The assistance could not be stopped: the server did not confirm it. Try again.",
        "You no longer have access to the user's page: you are signed out, or no longer allowed to assist. Trying again.");

    /// <summary>The texts for the request's culture (<c>UseRequestLocalization</c>), French unless it is English.</summary>
    public static RemoteAssistanceTexts For(HttpContext context)
    {
        var culture = context.Features.Get<IRequestCultureFeature>()?.RequestCulture.UICulture ?? CultureInfo.CurrentUICulture;
        return culture.TwoLetterISOLanguageName == "en" ? English : French;
    }
}

/// <summary>
/// The assistant's page: a complete HTML document with the code form, the state, the stop button and the frame the
/// user's page is shown in. The frame is sandboxed without any permission (no script, no form, no navigation, an
/// opaque origin, so the requests it makes never carry the assistant's same-site cookies), and the page's content
/// security policy, inherited by the frame, lets nothing load from another site.
/// </summary>
internal static class RemoteAssistanceViewerPage
{
    /// <summary>Encodes markup characters only: the accented texts stay readable in the source.</summary>
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    /// <summary>The content security policy of the page and of the frame it shows the user's page in.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
        + "font-src 'self' data:; frame-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    /// <summary>The page, its addresses under <paramref name="address"/>, the base path of the application included.</summary>
    public static string Render(string address, RemoteAssistanceTexts texts)
    {
        const string CodeDigits = "{6}";
        var encoder = Encoder;
        string E(string text) => encoder.Encode(text);
        var prefix = address.TrimEnd('/');
        return $"""
            <!DOCTYPE html>
            <html lang="{texts.Language}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{E(texts.Title)}</title>
            <script src="{E(prefix)}/viewer.js" defer></script>
            </head>
            <body data-lyra-remote-assistance="{E(prefix)}" data-text-invalid="{E(texts.Invalid)}" data-text-refused="{E(texts.Refused)}" data-text-watching="{E(texts.Watching)}" data-text-ended="{E(texts.Ended)}" data-text-waiting="{E(texts.Waiting)}" data-text-out-of-date="{E(texts.OutOfDate)}" data-text-failed="{E(texts.Failed)}" data-text-disconnected="{E(texts.Disconnected)}" data-text-not-stopped="{E(texts.NotStopped)}" data-text-no-access="{E(texts.NoAccess)}">
            <h1>{E(texts.Title)}</h1>
            <form id="lyra-ra-form">
            <label for="lyra-ra-code">{E(texts.CodeLabel)}</label>
            <input id="lyra-ra-code" name="code" inputmode="numeric" autocomplete="off" pattern="[0-9]{CodeDigits}" maxlength="6" required>
            <button type="submit">{E(texts.Watch)}</button>
            </form>
            <p id="lyra-ra-status" role="status" aria-live="polite"></p>
            <section id="lyra-ra-session" hidden>
            <p id="lyra-ra-info"></p>
            <button id="lyra-ra-stop" type="button">{E(texts.Stop)}</button>
            <iframe id="lyra-ra-frame" title="{E(texts.FrameTitle)}" sandbox="" referrerpolicy="no-referrer"></iframe>
            </section>
            </body>
            </html>
            """;
    }
}
