<#
.SYNOPSIS
  Proves that a change to how src declares its sibling references left every project's evaluated
  ProjectReference and PackageReference items exactly as they were (issue #2645).

.DESCRIPTION
  Extracts -Base (default: the merge-base of HEAD and origin/main) with `git archive` into a fresh
  folder under the system temp, then for every csproj under src in BOTH trees evaluates
  `dotnet msbuild -getItem:ProjectReference -getItem:PackageReference` in Debug and Release, with
  UseLocalSiblings true and false (four runs per project per tree, four at a time) and compares the
  items per project and configuration as SETS, since a converter's items land after the project body.

  A ProjectReference is keyed by its FullPath made relative to its own tree's repo root, so the same
  sibling compares equal however the Include was spelled; a PackageReference by its Identity. The
  remaining metadata is compared, leaving out DefiningProject*, the path-spelling and file-time
  well-known metadata, and empty values (MSBuild reads an empty metadata as absent).

  Prints each difference, then one summary line. Exits 1 on any difference, on a project found in only
  one tree, or on an evaluation that fails.
#>
[CmdletBinding()]
param(
    [string] $Base
)

$ErrorActionPreference = 'Stop'

$planeRoot = (git rev-parse --show-toplevel).Trim()
if (-not $Base) {
    $Base = (git -C $planeRoot merge-base HEAD origin/main).Trim()
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('sibref-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot | Out-Null
$baseTree = Join-Path $tempRoot 'base'
New-Item -ItemType Directory -Path $baseTree | Out-Null

$ignored = [System.Collections.Generic.HashSet[string]]::new([string[]]@(
        'Identity', 'FullPath', 'RootDir', 'Directory', 'RelativeDir', 'RecursiveDir', 'Filename',
        'Extension', 'ModifiedTime', 'CreatedTime', 'AccessedTime'), [StringComparer]::OrdinalIgnoreCase)

try {
    $tar = Join-Path $tempRoot 'base.tar'
    git -C $planeRoot archive --format=tar -o $tar $Base -- src Directory.Packages.props global.json
    if ($LASTEXITCODE -ne 0) { throw "git archive of $Base failed" }
    tar -xf $tar -C $baseTree
    if ($LASTEXITCODE -ne 0) { throw 'tar extraction failed' }
    Remove-Item $tar

    function Get-Projects([string] $tree) {
        $src = Join-Path $tree 'src'
        Get-ChildItem -Path $src -Filter *.csproj -Recurse -File |
            Where-Object { $_.FullName -notmatch '[\\/](obj|bin|obj-aot|bin-aot|node_modules)[\\/]' } |
            ForEach-Object { [IO.Path]::GetRelativePath($tree, $_.FullName).Replace('\', '/') } |
            Sort-Object
    }

    $trees = [ordered]@{ base = $baseTree; head = $planeRoot }
    $projects = @{}
    foreach ($name in $trees.Keys) { $projects[$name] = @(Get-Projects $trees[$name]) }

    $problems = [System.Collections.Generic.List[string]]::new()
    foreach ($p in $projects['base']) { if ($projects['head'] -notcontains $p) { $problems.Add("project only in base ($Base): $p") } }
    foreach ($p in $projects['head']) { if ($projects['base'] -notcontains $p) { $problems.Add("project only in head: $p") } }

    $common = @($projects['head'] | Where-Object { $projects['base'] -contains $_ })

    $jobs = foreach ($name in $trees.Keys) {
        foreach ($p in $common) {
            foreach ($config in 'Debug', 'Release') {
                foreach ($local in 'true', 'false') {
                    [pscustomobject]@{ Tree = $name; Root = $trees[$name]; Project = $p; Config = $config; Local = $local }
                }
            }
        }
    }

    $results = $jobs | ForEach-Object -ThrottleLimit 4 -Parallel {
        $j = $_
        $proj = Join-Path $j.Root $j.Project
        $out = & dotnet msbuild $proj -nologo -nr:false -getItem:ProjectReference -getItem:PackageReference `
            "-p:Configuration=$($j.Config)" "-p:UseLocalSiblings=$($j.Local)" 2>&1 | Out-String
        $exit = $LASTEXITCODE
        $items = $null
        $failure = $null
        if ($exit -ne 0) {
            $failure = "dotnet msbuild exited $exit : " + $out.Trim()
        }
        else {
            $start = $out.IndexOf('{')
            if ($start -lt 0) { $failure = 'no JSON in output: ' + $out.Trim() }
            else {
                try { $items = ($out.Substring($start) | ConvertFrom-Json -AsHashtable -Depth 20)['Items'] }
                catch { $failure = 'unreadable JSON: ' + $_.Exception.Message }
            }
        }
        [pscustomobject]@{ Job = $j; Items = $items; Error = $failure }
    }

    function ConvertTo-Map($result) {
        $j = $result.Job
        $projDir = Split-Path (Join-Path $j.Root $j.Project)
        $map = @{}
        foreach ($kind in 'ProjectReference', 'PackageReference') {
            $list = $result.Items[$kind]
            if ($null -eq $list) { continue }
            foreach ($item in $list) {
                $meta = [ordered]@{}
                foreach ($k in ($item.Keys | Sort-Object)) {
                    if ($ignored.Contains($k) -or $k -like 'DefiningProject*') { continue }
                    $v = [string]$item[$k]
                    if ($v -eq '') { continue }
                    $meta[$k] = $v
                }
                if ($kind -eq 'ProjectReference') {
                    $full = if ($item.ContainsKey('FullPath') -and $item['FullPath']) { $item['FullPath'] }
                            else { [IO.Path]::GetFullPath([string]$item['Identity'], $projDir) }
                    $key = 'ProjectReference ' + [IO.Path]::GetRelativePath($j.Root, $full).Replace('\', '/')
                }
                else {
                    $key = 'PackageReference ' + $item['Identity']
                }
                # A duplicated reference must stay visible: a second item with the same key gets a numbered
                # key of its own, so a head that holds one more (or fewer) copy than base is a difference.
                $uniqueKey = $key
                $copy = 1
                while ($map.ContainsKey($uniqueKey)) { $copy++; $uniqueKey = "$key (copy $copy)" }
                $map[$uniqueKey] = $meta
            }
        }
        $map
    }

    $byKey = @{}
    foreach ($r in $results) {
        $j = $r.Job
        $byKey["$($j.Tree)|$($j.Project)|$($j.Config)|$($j.Local)"] = $r
    }

    $compared = 0
    $itemsCompared = 0
    $differences = 0
    foreach ($p in $common) {
        foreach ($config in 'Debug', 'Release') {
            foreach ($local in 'true', 'false') {
                $label = "$p $config UseLocalSiblings=$local"
                $a = $byKey["base|$p|$config|$local"]
                $b = $byKey["head|$p|$config|$local"]
                $failed = $false
                foreach ($pair in @(@('base', $a), @('head', $b))) {
                    if ($pair[1].Error) {
                        $problems.Add("evaluation failed in $($pair[0]): $label : $($pair[1].Error)")
                        $failed = $true
                    }
                }
                if ($failed) { continue }
                $compared++
                $ma = ConvertTo-Map $a
                $mb = ConvertTo-Map $b
                $itemsCompared += $ma.Count
                foreach ($k in ($ma.Keys + $mb.Keys | Sort-Object -Unique)) {
                    if (-not $mb.ContainsKey($k)) { $differences++; Write-Output "DIFF $label : only in base: $k"; continue }
                    if (-not $ma.ContainsKey($k)) { $differences++; Write-Output "DIFF $label : only in head: $k"; continue }
                    $sa = ($ma[$k].GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join '; '
                    $sb = ($mb[$k].GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join '; '
                    if ($sa -ne $sb) {
                        $differences++
                        Write-Output "DIFF $label : $k"
                        Write-Output "    base: $sa"
                        Write-Output "    head: $sb"
                    }
                }
            }
        }
    }

    foreach ($p in $problems) { Write-Output "PROBLEM $p" }

    $groups = $compared
    Write-Output ("Compared {0} projects x 4 configurations ({1} project-configurations, {2} items), {3} differences, {4} problems (base {5})" -f `
            $common.Count, $groups, $itemsCompared, $differences, $problems.Count, $Base.Substring(0, [Math]::Min(9, $Base.Length)))

    if ($differences -gt 0 -or $problems.Count -gt 0) { exit 1 }
    exit 0
}
finally {
    Remove-Item -Recurse -Force $tempRoot -ErrorAction SilentlyContinue
}
