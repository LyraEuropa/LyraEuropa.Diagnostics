#!/usr/bin/env pwsh
# SPDX-License-Identifier: EUPL-1.2
<#
.SYNOPSIS
    The Node.js tests of the browser scripts, as they ship.
.DESCRIPTION
    What the browser masks and redacts before anything leaves it (the remote assistance page serializer and its
    two scripts with their banner, their stop and their failures, the shared
    redaction cases, the bug report client and its screenshot) is only proved by these scripts; continuous integration runs them.
    remote-assistance-browser.mjs and bug-report-browser.mjs drive a real browser, without a window: an installed Chrome, Edge or Chromium, or the one
    BROWSER_PATH names. remote-assistance-link.mjs also runs the sample application, built first, and watches a page through a slow
    link over HTTP/2. No package: Node.js 18 or later. A missing browser, a missing or an older Node.js is a failure,
    never a skip.
#>
$ErrorActionPreference = 'Stop'
$node = Get-Command node -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $node) {
    Write-Host 'ERROR: the browser script tests need Node.js 18 or later, and no "node" was found. Install it from https://nodejs.org.' -ForegroundColor Red
    exit 1
}
$version = "$(& $node.Source --version)"
if ($version -notmatch '^v(\d+)\.' -or [int]$Matches[1] -lt 18) {
    Write-Host "ERROR: the browser script tests need Node.js 18 or later, found '$version'." -ForegroundColor Red
    exit 1
}
$tests = Join-Path (Split-Path $PSScriptRoot -Parent) 'tests'
$failed = @()
foreach ($test in 'remote-assistance-serializer.mjs', 'remote-assistance-client.mjs', 'remote-assistance-browser.mjs', 'redaction-cases.mjs', 'bug-report-client.mjs', 'bug-report-browser.mjs') {
    & $node.Source (Join-Path $tests $test)
    if ($LASTEXITCODE -ne 0) { $failed += $test }
}
# The last one needs the real server, over HTTPS: the sample application.
$sample = Join-Path (Split-Path $PSScriptRoot -Parent) 'samples/LyraEuropa.Diagnostics.Sample.Web'
& dotnet build $sample --framework net11.0 --configuration Release --nologo --verbosity quiet
if ($LASTEXITCODE -eq 0) { & $node.Source (Join-Path $tests 'remote-assistance-link.mjs') (Join-Path $sample 'bin/Release/net11.0') }
if ($LASTEXITCODE -ne 0) { $failed += 'remote-assistance-link.mjs' }
if ($failed) {
    Write-Host "ERROR: browser script tests failed: $($failed -join ', ')." -ForegroundColor Red
    exit 1
}
exit 0
