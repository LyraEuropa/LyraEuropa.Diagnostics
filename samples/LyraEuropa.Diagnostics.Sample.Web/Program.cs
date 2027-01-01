// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using LyraEuropa.Diagnostics.Sample.Web;
using LyraEuropa.Diagnostics.Sample.Web.Components;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddLyraFileLogging();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options => options.LoginPath = "/signin");
builder.Services.AddAuthorizationBuilder().AddPolicy("Admin", policy => policy.RequireRole("Admin"));
builder.Services.AddLyraPerformance();
builder.Services.AddLyraLogs();
builder.Services.AddLyraBugReports();
builder.Services.AddLyraRemoteAssistance();
builder.Services.AddSingleton<LyraEuropa.Diagnostics.BugReports.IBugReportStateProvider, SampleState>();

var app = builder.Build();

// "PathBase": "/office" (or --PathBase /office) serves the sample under a base path, as a virtual application does.
if (builder.Configuration["PathBase"] is { Length: > 0 } pathBase)
{
    app.UsePathBase(pathBase);
    app.UseRouting();
}

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets();

// A sign-in for the sample only: it trusts the role picked in the form. A real host uses its own identity provider.
app.MapGet("/signin", (HttpContext context, IAntiforgery antiforgery) => SampleSignIn.Page(context.Request.PathBase, antiforgery.GetAndStoreTokens(context)));
app.MapPost("/signin", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await antiforgery.IsRequestValidAsync(context))
        return Results.BadRequest();
    var form = await context.Request.ReadFormAsync();
    var role = form["role"] == "Admin" ? "Admin" : "User";
    var identity = new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, role == "Admin" ? "u-0001" : "u-0002"), new Claim(ClaimTypes.Name, role == "Admin" ? "Ada Admin" : "Uma User"), new Claim(ClaimTypes.Role, role)],
        CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(new ClaimsPrincipal(identity));
    return Results.LocalRedirect("~/");
});
app.MapPost("/signout", async (HttpContext context) =>
{
    await context.SignOutAsync();
    return Results.LocalRedirect("~/signin");
});

// A call that fails on purpose, so a report shows a failed call and a server error.
app.MapGet("/api/broken", (ILogger<Program> logger) =>
{
    logger.LogError("The sample's broken endpoint failed on purpose");
    return Results.Problem("This endpoint fails on purpose.", statusCode: StatusCodes.Status500InternalServerError);
});

app.MapLyraPerformance().RequireAuthorization("Admin");
app.MapLyraLogs().RequireAuthorization("Admin");
// The same figures and logs as JSON, for screens of your own.
app.MapLyraPerformanceApi("Admin");
app.MapLyraLogsApi("Admin");
app.MapLyraBugReports("Admin");
app.MapLyraRemoteAssistance();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization();

app.Run();
