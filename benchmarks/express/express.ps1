#Requires -Version 7
<#
.SYNOPSIS
Express A/B of two builds of the benchmark app on a cache of real data: before, after, after, before (ABBA), in one sitting.

.DESCRIPTION
Each of the four runs imports the same source cache, reads its day files, compacts to each format and reads the archive. Each build
runs twice, so its own run-to-run spread is the noise floor compare-express.py holds a change against. Run it on an idle machine.

.EXAMPLE
./express.ps1 -Before ../apps/main -After ../apps/change -Source D:\MarketData\Cache -WorkRoot D:\CacheBench\express -Name main-vs-change
#>
param(
    # Folder of the "before" build, published with dotnet publish
    [Parameter(Mandatory)] [string] $Before,
    # Folder of the "after" build
    [Parameter(Mandatory)] [string] $After,
    # Cache of real data to import; only read
    [Parameter(Mandatory)] [string] $Source,
    # Folder that holds the express runs; outside the source
    [Parameter(Mandatory)] [string] $WorkRoot,
    # Name of this comparison: a new folder under WorkRoot
    [Parameter(Mandatory)] [string] $Name,
    [string[]] $Formats = @('DbnPack'),
    [int] $Queries = 300,
    [int] $Seed = 20261201
)

$ErrorActionPreference = 'Stop'
$Before, $After, $Source, $WorkRoot = foreach ($path in $Before, $After, $Source, $WorkRoot) { [IO.Path]::GetFullPath($path, $PWD.Path) }
$exe = if ($IsWindows) { 'Databento.CSharpApiClient.Caching.Benchmarks.exe' } else { 'Databento.CSharpApiClient.Caching.Benchmarks' }
foreach ($app in $Before, $After) {
    if (-not (Test-Path (Join-Path $app $exe))) { throw "$app holds no $exe" }
}

$busy = Get-Process -Name 'Databento.CSharpApiClient.Caching.Benchmarks' -ErrorAction SilentlyContinue
if ($busy) { throw "Another benchmark is running (pid $($busy.Id -join ', ')); its load would skew the timings." }

$root = Join-Path $WorkRoot $Name
if (Test-Path $root) { throw "$root exists: pick another -Name" }
New-Item -ItemType Directory $root | Out-Null
$log = Join-Path $root 'express.log'
"started $(Get-Date -Format o): before $Before, after $After, formats $($Formats -join ','), $Queries queries a pass" | Add-Content $log

$order = @(@{ Label = 'A1'; App = $Before }, @{ Label = 'B1'; App = $After }, @{ Label = 'B2'; App = $After }, @{ Label = 'A2'; App = $Before })
foreach ($run in $order) {
    $first = $true
    foreach ($format in $Formats) {
        $tag = "$($run.Label)-$($format.ToLowerInvariant())"
        $work = Join-Path $root $tag
        $settings = Join-Path $root "$tag.json"
        [ordered]@{
            WorkFolder = $work; SourceCache = $Source; ArchiveFormat = $format; Parallelism = 8; MaxParallelGroups = 8
            RandomQueries = $Queries; SequentialQueries = $Queries; QueryParallelism = @(1, 8); Seed = $Seed
        } | ConvertTo-Json | Set-Content $settings -Encoding utf8NoBOM

        # day files are read once a run, from the first format's import: they do not depend on the archive format
        $steps = if ($first) { 'import', 'query', 'compact', 'query' } else { 'import', 'compact', 'query' }
        foreach ($step in $steps) {
            $started = Get-Date
            & (Join-Path $run.App $exe) $step --settings $settings --run run *>> (Join-Path $root "$tag.log")
            $code = $LASTEXITCODE
            "$($run.Label) $format $step exit $code $([int]((Get-Date) - $started).TotalSeconds)s" | Add-Content $log
            if ($code -ne 0) { throw "$($run.Label) $format $step failed with exit $code" }
        }

        # keep the results, drop the data
        foreach ($folder in 'cache', 'reference', 'restored', 'staging', 'backups') {
            $path = Join-Path $work $folder
            if (Test-Path $path) { Remove-Item $path -Recurse -Force }
        }

        $first = $false
    }
}

"finished $(Get-Date -Format o)" | Add-Content $log
