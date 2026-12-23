#!/usr/bin/env pwsh
# SPDX-License-Identifier: EUPL-1.2
<#
.SYNOPSIS
    The Node.js tests of the browser scripts, as they ship.
.DESCRIPTION
    What the browser masks and redacts before anything leaves it (the remote assistance page serializer, the shared
    redaction cases, the bug report client) is only proved by these scripts. ylaunch.ps1 runs them with every test run,
    so before every push, and continuous integration runs them too. No package: Node.js 18 or later, and a missing or
    older Node.js is a failure, never a skip.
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
foreach ($test in 'remote-assistance-serializer.mjs', 'redaction-cases.mjs', 'bug-report-client.mjs') {
    & $node.Source (Join-Path $tests $test)
    if ($LASTEXITCODE -ne 0) { $failed += $test }
}
if ($failed) {
    Write-Host "ERROR: browser script tests failed: $($failed -join ', ')." -ForegroundColor Red
    exit 1
}
exit 0
