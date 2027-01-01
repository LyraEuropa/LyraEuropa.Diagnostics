# crap-gate 4
#
# CRAP gate. DO NOT EDIT A COPY: this file is copied verbatim into scripts/ of every .NET repository.
# Everything project-specific lives in the repository's .config/crap-exceptions.json.
#
# Score of a method: CC^2 * (1 - line coverage)^3 + CC, read from the coverlet Cobertura reports found
# under -CoverageRoot (cyclomatic complexity and line hits). Several reports are merged: a line is covered
# when any report hit it. A line is identified by its file's full path, the report's <source> joined to
# the class filename: two reports rooted at different sources name the same file differently, and keying
# on the bare filename counted its lines twice and halved its coverage. A method above the threshold fails unless the exceptions file admits it with a
# reason and a complexity ceiling. Left out as generated code: Razor BuildRenderTree, lambdas and their
# closure classes, files under obj/, *.g.cs, *.g.i.cs, *.Designer.cs and EF Core Migrations/. An async or
# iterator state machine (Type/<Name>d__N.MoveNext) is scored under its source method's name. Each overload is
# scored on its own: merged under one name, a complex uncovered overload was diluted in the lines of a covered
# one and passed. File (letter case ignored), class, method and signature, without the ordinal the compiler gives a
# state machine or a local function, tell most overloads apart. A generic method and its non-generic twin share all
# of them (the signature has no generic arity): the methods of one assembly in one report are always distinct, and
# they match the method of another report only when both hold a line with the same number.
# Known limits: a method whose reports share no line (a body wholly different per target framework), or whose
# signature differs between them, is scored once for each.
#
# Exceptions file:
#   { "exceptions":    [ { "method": "Namespace.Type::Method", "complexity": 40, "reason": "..." } ],
#     "excludedFiles": [ { "pattern": "*/Localization/PluralRules.cs", "reason": "..." } ] }
# Overloads above the threshold take one entry each under that name: the highest ceiling goes to the most complex.
# An exception that no longer serves, or whose ceiling is above the method's complexity, fails the gate,
# and so does an excluded-file pattern that matches no scored file: the list only ever shrinks to the truth.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$CoverageRoot,
    [string]$ExceptionsPath,
    [double]$Threshold = 30,
    # Writes the method scores to this CSV, for review; the gate itself never reads it.
    [string]$ReportPath
)

$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture

$resolvedRoot = Resolve-Path -LiteralPath $CoverageRoot
if (-not $ExceptionsPath) {
    $ExceptionsPath = Join-Path (Split-Path -Parent $PSScriptRoot) '.config\crap-exceptions.json'
}
$reports = @(Get-ChildItem -LiteralPath $resolvedRoot -Recurse -File -Filter '*.cobertura*.xml' |
    Where-Object FullName -NotMatch '[\\/](In|Out)[\\/]')
if ($reports.Count -eq 0) {
    throw "No Cobertura report under ${resolvedRoot}: coverage was not collected, the gate cannot score anything."
}

# The identity of a method, or $null for generated code.
function Get-MethodKey([string]$className, [string]$methodName) {
    if ($methodName -eq 'BuildRenderTree') { return $null }
    $owner = $className
    $name = $methodName
    $nested = $className.IndexOf('/')
    if ($nested -ge 0) {
        $owner = $className.Substring(0, $nested)
        $inner = $className.Substring($nested + 1)
        # Closure classes (<>c, <>c__DisplayClass) hold lambda bodies: generated.
        if ($inner.StartsWith('<>c')) { return $null }
        if ($inner -match '^<(?<source>[^>]+)>d__\d+$') {
            if ($Matches.source -like '*b__*') { return $null }
            $name = $Matches.source
        }
        else {
            $owner = $className
        }
    }
    # Lambdas compiled into the type itself.
    if ($name -match '^<[^>]*>b__') { return $null }
    # Local functions: <Outer>g__Inner|n_m, scored as Outer.Inner.
    if ($name -match '^<(?<outer>[^>]+)>g__(?<inner>[^|]+)\|') { $name = "$($Matches.outer).$($Matches.inner)" }
    return "${owner}::$name"
}

# The full path of a class file: a rooted filename as is, otherwise joined to the report source that holds
# it (the first source when none does, the file being absent from this machine).
function Resolve-ClassFile([string]$file, [string[]]$sources) {
    if ([IO.Path]::IsPathRooted($file) -or $sources.Count -eq 0) { $full = $file }
    else {
        $full = Join-Path $sources[0] $file
        foreach ($source in $sources) {
            $candidate = Join-Path $source $file
            if (Test-Path -LiteralPath $candidate) { $full = $candidate; break }
        }
    }
    return [IO.Path]::GetFullPath($full).Replace('\', '/')
}

function Test-GeneratedFile([string]$file) {
    $path = $file.Replace('\', '/')
    return ($path -match '(^|/)obj/' -or $path -match '\.(g|g\.i|Designer)\.cs$' -or $path -match '(^|/)Migrations/')
}

$exceptions = @()
$excludedFiles = @()
if (Test-Path -LiteralPath $ExceptionsPath) {
    $config = Get-Content -LiteralPath $ExceptionsPath -Raw | ConvertFrom-Json
    if ($config.PSObject.Properties['exceptions']) { $exceptions = @($config.exceptions | Where-Object { $_ }) }
    if ($config.PSObject.Properties['excludedFiles']) { $excludedFiles = @($config.excludedFiles | Where-Object { $_ }) }
}

$failures = [Collections.Generic.List[string]]::new()
foreach ($excluded in $excludedFiles) {
    if ([string]::IsNullOrWhiteSpace([string]$excluded.pattern)) { $failures.Add('An excluded file names no pattern.'); continue }
    if ([string]::IsNullOrWhiteSpace([string]$excluded.reason)) { $failures.Add("Excluded file '$($excluded.pattern)' has no reason.") }
}
$excludedUsed = @{}

# One entry per method overload, its figures merged across every report. The name the exceptions file uses is shared by
# the overloads. Entries are grouped by what Cobertura writes of a method; a group holds one entry per twin.
$methods = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
foreach ($report in $reports) {
    [xml]$coverage = Get-Content -LiteralPath $report.FullName -Raw
    # A report without any class means the collection failed (coverlet instruments the test output in place: another
    # process holding those assemblies leaves an empty file while the tests still pass). Scoring it would read every
    # method it should have covered as 0 %, so the gate refuses it instead of reporting false CRAP scores.
    if (@($coverage.coverage.packages.package.classes.class | Where-Object { $_ }).Count -eq 0) {
        throw "Cobertura report without any class: $($report.FullName). Coverage was not collected (another process probably held the test assemblies): run the tests again."
    }
    $sources = @($coverage.coverage.sources.source | Where-Object { $_ } | ForEach-Object { [string]$_ })
    foreach ($package in @($coverage.coverage.packages.package)) {
    # The entries this assembly of this report already feeds: two of its methods are never the same one.
    $claimed = [Collections.Generic.HashSet[object]]::new()
    foreach ($class in @($package.classes.class)) {
        if ($null -eq $class) { continue }
        $relative = [string]$class.filename
        $file = Resolve-ClassFile $relative $sources
        if (Test-GeneratedFile $file) { continue }
        $skip = $false
        foreach ($excluded in $excludedFiles) {
            $pattern = ([string]$excluded.pattern).Replace('\', '/')
            if ($excluded.pattern -and ($file -like $pattern -or $relative.Replace('\', '/') -like $pattern)) {
                $excludedUsed[[string]$excluded.pattern] = $true
                $skip = $true
            }
        }
        if ($skip) { continue }
        foreach ($method in @($class.methods.method)) {
            if ($null -eq $method) { continue }
            $key = Get-MethodKey ([string]$class.name) ([string]$method.name)
            if ($null -eq $key) { continue }
            $lines = @($method.lines.line | Where-Object { $_ })
            if ($lines.Count -eq 0) { continue }
            $complexity = [double]::Parse([string]$method.complexity, $invariant)
            # The compiler's ordinal of a state machine or a local function moves with the target framework.
            $overload = @($file.ToUpperInvariant(), ([string]$class.name -replace '>d__\d+', '>d'),
                ([string]$method.name -replace '\|\d+_\d+', ''), [string]$method.signature) -join '|'
            if (-not $methods.ContainsKey($overload)) { $methods[$overload] = [Collections.Generic.List[object]]::new() }
            $entry = $null
            foreach ($twin in $methods[$overload]) {
                if (-not $claimed.Contains($twin) -and @($lines | Where-Object { $twin.Lines.ContainsKey("$file#$($_.number)") }).Count -gt 0) {
                    $entry = $twin
                    break
                }
            }
            if ($null -eq $entry) {
                $entry = @{ Key = $key; File = $file; Line = [int]$lines[0].number; Complexity = $complexity; Lines = @{} }
                $methods[$overload].Add($entry)
            }
            [void]$claimed.Add($entry)
            $entry.Complexity = [Math]::Max($entry.Complexity, $complexity)
            foreach ($line in $lines) {
                $number = "$file#$($line.number)"
                $hit = [long]$line.hits -gt 0
                $entry.Lines[$number] = [bool]$entry.Lines[$number] -or $hit
            }
        }
    }
    }
}

foreach ($excluded in $excludedFiles) {
    if ($excluded.pattern -and -not $excludedUsed.ContainsKey([string]$excluded.pattern)) {
        $failures.Add("Excluded file '$($excluded.pattern)' matches no scored file: remove it.")
    }
}

$entries = @(foreach ($m in $methods.Values | ForEach-Object { $_ }) {
    $valid = $m.Lines.Count
    $covered = @($m.Lines.Values | Where-Object { $_ }).Count
    $uncovered = 1 - ($covered / $valid)
    [pscustomobject]@{
        Key        = $m.Key
        File       = $m.File
        Line       = $m.Line
        Complexity = $m.Complexity
        Coverage   = $covered / $valid
        Score      = ($m.Complexity * $m.Complexity * [Math]::Pow($uncovered, 3)) + $m.Complexity
    }
})
if ($entries.Count -eq 0) {
    throw 'The coverage reports hold no scorable method.'
}

if ($ReportPath) {
    $entries | Sort-Object Score -Descending | Export-Csv -LiteralPath $ReportPath -NoTypeInformation -Encoding utf8
}

$byKey = @{}
foreach ($exception in $exceptions) {
    if ([string]::IsNullOrWhiteSpace([string]$exception.method)) {
        $failures.Add('An exception names no method.')
        continue
    }
    if (-not $byKey.ContainsKey($exception.method)) { $byKey[$exception.method] = [Collections.Generic.List[object]]::new() }
    $byKey[$exception.method].Add($exception)
    if ([string]::IsNullOrWhiteSpace([string]$exception.reason)) {
        $failures.Add("$($exception.method) is admitted without a reason.")
    }
}

# The overloads above the threshold under each name, the most complex first.
$above = @{}
foreach ($entry in $entries | Where-Object Score -gt $Threshold | Sort-Object Complexity, Score -Descending) {
    if (-not $above.ContainsKey($entry.Key)) { $above[$entry.Key] = [Collections.Generic.List[object]]::new() }
    $above[$entry.Key].Add($entry)
}

# One exception admits one overload: the highest ceiling goes to the most complex.
foreach ($name in $above.Keys | Sort-Object) {
    $admitted = @(if ($byKey.ContainsKey($name)) { $byKey[$name] | Sort-Object { [double]$_.complexity } -Descending })
    for ($i = 0; $i -lt $above[$name].Count; $i++) {
        $entry = $above[$name][$i]
        $where = "$($entry.File):$($entry.Line)"
        if ($i -ge $admitted.Count) {
            $failures.Add(('{0} scores {1:N1} (complexity {2}, lines covered {3:P0}) above {4}, {5}: split it or cover it.' -f
                $entry.Key, $entry.Score, $entry.Complexity, $entry.Coverage, $Threshold, $where))
        }
        elseif ($entry.Complexity -gt [double]$admitted[$i].complexity) {
            $failures.Add("$($entry.Key) grew to complexity $($entry.Complexity), above its admitted ceiling $($admitted[$i].complexity), ${where}.")
        }
        elseif ($entry.Complexity -lt [double]$admitted[$i].complexity) {
            $failures.Add("$($entry.Key) is down to complexity $($entry.Complexity): lower its ceiling from $($admitted[$i].complexity), ${where}.")
        }
    }
}

foreach ($name in $byKey.Keys | Sort-Object) {
    if (-not $above.ContainsKey($name)) {
        $failures.Add("$name no longer scores above $Threshold (or is gone): remove its exception.")
    }
    elseif ($byKey[$name].Count -gt $above[$name].Count) {
        $failures.Add("$name is admitted $($byKey[$name].Count) times for $($above[$name].Count) overload(s) above ${Threshold}: remove the extra exception.")
    }
}

if ($failures.Count -gt 0) {
    throw ("CRAP gate failed ($($failures.Count)):`n  " + ($failures -join "`n  "))
}

Write-Host ("CRAP gate passed: {0} methods scored from {1} report(s), none above {2} outside the {3} justified exception(s) and {4} excluded file pattern(s)." -f
    $entries.Count, $reports.Count, $Threshold, $exceptions.Count, $excludedFiles.Count) -ForegroundColor Green
