// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Microsoft.AspNetCore.Antiforgery;

namespace LyraEuropa.Diagnostics.Sample.Web;

/// <summary>The sample's sign-in page: pick a role, no password (the sample has no real users).</summary>
internal static class SampleSignIn
{
    public static IResult Page(PathString pathBase, AntiforgeryTokenSet tokens) => Results.Content(
        $"""
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8" /><title>Sign in</title></head>
        <body>
        <main>
            <h1>Sign in to the sample</h1>
            <form method="post" action="{WebUtility.HtmlEncode(pathBase.ToUriComponent())}/signin">
                <input type="hidden" name="{WebUtility.HtmlEncode(tokens.FormFieldName)}" value="{WebUtility.HtmlEncode(tokens.RequestToken)}" />
                <button type="submit" name="role" value="Admin">Sign in as an administrator</button>
                <button type="submit" name="role" value="User">Sign in as a user</button>
            </form>
        </main>
        </body>
        </html>
        """, "text/html; charset=utf-8");
}
