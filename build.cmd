@echo off
setlocal EnableExtensions DisableDelayedExpansion
if /I "%~1"=="--run" goto run
"%ComSpec%" /d /k ""%~f0" --run "%~1"" & exit /b

:run
set "BUILD_LAUNCHER_FILE=%~f0"
set "BUILD_LAUNCHER_DIRECTORY=%~dp0"
set "BUILD_LAUNCHER_INPUT=%~2"
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$source = [IO.File]::ReadAllText($env:BUILD_LAUNCHER_FILE); $marker = [regex]::Match($source, '(?m)^:: POWERSHELL_PAYLOAD\r?\n'); if (-not $marker.Success) { throw 'Build launcher payload not found.' }; & ([scriptblock]::Create($source.Substring($marker.Index + $marker.Length)))"
exit /b %ERRORLEVEL%

:: POWERSHELL_PAYLOAD
$ErrorActionPreference = 'Stop'
$exitCode = 1
$work = $null
$mutex = $null
$locked = $false
$script:log = $null
$script:display = [System.Collections.Generic.List[object]]::new()
$script:renderClock = [Diagnostics.Stopwatch]::StartNew()
$script:interactive = $false
$root = [IO.Path]::GetFullPath($env:BUILD_LAUNCHER_DIRECTORY).TrimEnd([char[]]@('\','/'))

# Bound the visible output by physical console rows, not by logical messages.
# Keep the complete, unfiltered command output in a single overwritten log.
function Wrap-Line([string]$text, [int]$width) {
    if ($text.Length -le $width) { return $text }
    $indent = [Math]::Min(([regex]::Match($text, '^\s*').Length + 2), [Math]::Floor($width / 4))
    $prefix = ' ' * $indent
    while ($text.Length -gt $width) {
        $cut = $text.LastIndexOf(' ', $width)
        if ($cut -le $indent) { $cut = $width }
        $text.Substring(0, $cut).TrimEnd()
        $text = $prefix + $text.Substring($cut).TrimStart()
    }
    $text
}

function Show-Console([switch]$Force) {
    if (-not $script:interactive) { return }
    if (-not $Force -and $script:renderClock.ElapsedMilliseconds -lt 180) { return }
    try {
        $width = [Math]::Max(1, [Console]::WindowWidth - 1)
        # Leave room for the cmd prompt after the build exits.
        $height = [Math]::Max(1, [Console]::WindowHeight - 3)
        $rows = [System.Collections.Generic.List[object]]::new()
        foreach ($entry in $script:display) {
            foreach ($part in @(Wrap-Line $entry.Text $width)) {
                $rows.Add([pscustomobject]@{ Text = $part; Color = $entry.Color; Kind = $entry.Kind })
            }
        }
        $visible = $rows
        if ($rows.Count -gt $height) {
            $visible = [System.Collections.Generic.List[object]]::new()
            $pinned = @($rows | Where-Object Kind -eq 'Project')
            if ($pinned.Count -gt 0 -and $height -ge 5) { $visible.Add($pinned[0]) }
            $stage = @($rows | Where-Object Kind -eq 'Stage' | Select-Object -Last 1)
            if ($stage.Count -gt 0 -and $height -ge 6) { $visible.Add($stage[0]) }
            $remaining = $height - $visible.Count - 1
            if ($remaining -gt 0) {
                $tail = @($rows | Select-Object -Last $remaining)
                # The latest stage may already be in the tail. Avoid repeating it.
                $tail = @($tail | Where-Object { $visible -notcontains $_ })
                $omitted = $rows.Count - $visible.Count - $tail.Count
                $notice = "[$omitted earlier lines hidden; full log: .build/Build.log]"
                if ($notice.Length -gt $width) { $notice = '[See .build/Build.log]' }
                if ($notice.Length -gt $width) { $notice = $notice.Substring(0,$width) }
                $visible.Add([pscustomobject]@{ Text = $notice; Color = 'DarkGray'; Kind = 'Notice' })
                foreach ($row in $tail) { $visible.Add($row) }
            }
        }
        Clear-Host
        foreach ($row in $visible) {
            if ($row.Color) { Write-Host $row.Text -ForegroundColor $row.Color }
            else { Write-Host $row.Text }
        }
        $script:renderClock.Restart()
    }
    catch {
        # Redirected or unsupported hosts should receive ordinary output instead.
        $script:interactive = $false
        foreach ($entry in $script:display) { Write-Host $entry.Text }
    }
}

function Write-BuildLine([string]$text, [string]$color = '', [string]$kind = '', [switch]$SkipLog) {
    if ($script:log -and -not $SkipLog) { $script:log.WriteLine($text) }
    if ($script:interactive) {
        $script:display.Add([pscustomobject]@{ Text = $text; Color = $color; Kind = $kind })
        Show-Console
    }
    elseif ($color) { Write-Host $text -ForegroundColor $color }
    else { Write-Host $text }
}

function Find-Project([string]$directory) {
    $projects = @(Get-ChildItem -LiteralPath $directory -File -Filter '*.csproj')
    if ($projects.Count -eq 0) {
        $projects = @(Get-ChildItem -LiteralPath $directory -Recurse -File -Filter '*.csproj' |
            Where-Object { $_.FullName.Substring($directory.Length) -notmatch '[\\/](\.build|bin|obj|\.git)[\\/]' })
    }
    if ($projects.Count -ne 1) { throw 'Expected exactly one .csproj. Drag the intended project file onto build.cmd.' }
    return $projects[0]
}

function Remove-Extraction([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    $item = Get-Item -LiteralPath $path -Force
    if (-not $item.PSIsContainer -or $item.Parent.FullName -ine $testRoot -or $item.Name -notmatch '^ModBuildTester_[a-f0-9]{32}$') {
        throw "Refusing to remove an unrecognised extraction directory: $path"
    }
    $pending = New-Object 'System.Collections.Generic.Stack[System.IO.DirectoryInfo]'
    $pending.Push($item)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to follow a linked directory: $directory" }
        foreach ($entry in $directory.EnumerateFileSystemInfos()) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to follow a linked path: $entry" }
            if ($entry -is [IO.DirectoryInfo]) { $pending.Push($entry) }
        }
    }
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop; return }
        catch { if (-not (Test-Path -LiteralPath $path)) { return }; if ($attempt -eq 3) { throw }; Start-Sleep -Milliseconds 350 }
    }
}

function Get-SourceFiles([string]$directory) {
    foreach ($entry in @(Get-ChildItem -LiteralPath $directory -Force)) {
        if ($entry.Name -match '^(\.git|\.build|\.vs|\.idea|\.vscode|bin|obj|Package|Releases|BuildOutput|\.venv|__pycache__|secrets|BepInEx|Valheim_Data)$') { continue }
        if ($entry.Name -match '^(ModConfig\.(jsonc|json|props)|ModConfig\.generated\.props|ModConfig\.props\.example|\.env(\..*)?|LogOutput\.log|build\.log)$' -or $entry.Extension -match '^\.(zip|dll|pdb|mdb|user|suo|key|pfx|pyc)$') { continue }
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to follow a linked source path: $($entry.FullName)" }
        if ($entry.PSIsContainer) { Get-SourceFiles $entry.FullName }
        else { $entry }
    }
}

function Assert-SafeDestination([string]$path) {
    $current = [IO.Path]::GetFullPath($path)
    while ($current -ine $root) {
        if (-not $current.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Invalid project destination: $path" }
        if ((Test-Path -LiteralPath $current) -and ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to overwrite a linked path: $current"
        }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}

function Apply-Source([string]$sourceRoot, [string]$backup) {
    $incoming = @{}
    foreach ($file in @(Get-SourceFiles $sourceRoot)) {
        $relative = $file.FullName.Substring($sourceRoot.Length + 1)
        # Keep the working launcher so older source ZIPs cannot undo its import behaviour.
        if ($relative -ieq 'build.cmd' -or $relative -match '^[^\\/]+\.csproj$' -or $relative -ieq 'README.md' -or $relative -match '^tools[\\/](config\.py|deploy\.py|release\.py|launch\.py|extract\.ps1|show_log\.ps1)$') { continue }
        $incoming[$relative] = $file.FullName
    }
    $changes = [System.Collections.Generic.List[object]]::new()
    foreach ($relative in $incoming.Keys) {
        $target = Join-Path $root $relative
        Assert-SafeDestination $target
        if (Test-Path -LiteralPath $target -PathType Container) { throw "Cannot replace a directory with a file: $target" }
        $exists = Test-Path -LiteralPath $target -PathType Leaf
        if ($exists -and (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $incoming[$relative]).Hash) { continue }
        $changes.Add([pscustomobject]@{ Relative = $relative; Target = $target; Source = $incoming[$relative]; Existed = $exists })
    }
    # Full-source ZIPs replace the code tree. Do not remove unrelated root files or local assets.
    if ((Test-Path -LiteralPath (Join-Path $sourceRoot 'src') -PathType Container) -and (Test-Path -LiteralPath (Join-Path $root 'src') -PathType Container)) {
        Assert-SafeDestination (Join-Path $root 'src')
        foreach ($file in @(Get-SourceFiles (Join-Path $root 'src'))) {
            $relative = $file.FullName.Substring($root.Length + 1)
            if (-not $incoming.ContainsKey($relative)) {
                $changes.Add([pscustomobject]@{ Relative = $relative; Target = $file.FullName; Source = $null; Existed = $true })
            }
        }
    }
    if ($changes.Count -eq 0) { Write-BuildLine 'Source already up to date.'; return }
    # Back up all overwritten/deleted files before changing anything.
    foreach ($change in $changes) {
        if ($change.Existed) {
            $saved = Join-Path (Join-Path $backup 'files') $change.Relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved)) | Out-Null
            [IO.File]::Copy($change.Target, $saved, $false)
        }
    }
    [IO.Directory]::CreateDirectory($backup) | Out-Null
    $changes | ForEach-Object { if ($_.Existed) { "Previous: $($_.Relative)" } else { "Added: $($_.Relative)" } } | Set-Content -LiteralPath (Join-Path $backup 'Changes.txt') -Encoding UTF8
    $attempted = [System.Collections.Generic.List[object]]::new()
    try {
        foreach ($change in $changes) {
            Assert-SafeDestination $change.Target
            $attempted.Add($change)
            if ($change.Source) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($change.Target)) | Out-Null
                [IO.File]::Copy($change.Source, $change.Target, $true)
            }
            else { [IO.File]::Delete($change.Target) }
        }
    }
    catch {
        $failure = $_
        foreach ($change in $attempted) {
            try {
                if ($change.Existed) { [IO.File]::Copy((Join-Path (Join-Path $backup 'files') $change.Relative), $change.Target, $true) }
                elseif ([IO.File]::Exists($change.Target)) { [IO.File]::Delete($change.Target) }
            }
            catch { Write-BuildLine "WARNING: Could not restore $($change.Target). Backup: $backup" 'Yellow' }
        }
        throw $failure
    }
    Write-BuildLine "Source updated: $($changes.Count) file(s)." 'Green'
    Write-BuildLine "Previous files: $backup"
}

function Run-Step([string]$label, [string[]]$arguments) {
    $script:stepNumber++
    Write-BuildLine ''
    Write-BuildLine "[$script:stepNumber/$script:stepCount] $label" 'Cyan' 'Stage'
    Show-Console -Force
    $logging = @('-v:minimal', '-clp:NoSummary;ForceNoAlign;Verbosity=minimal', '-tl:off')
    $script:stepReportedError = $false
    # Windows PowerShell may wrap native stderr in ErrorRecords. Keep it as output
    # and use dotnet's exit code to decide whether the command failed.
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & dotnet @arguments @logging 2>&1 | ForEach-Object {
            $line = [string]$_
            if ($script:log) { $script:log.WriteLine($line) }
            if ($line -match '^\s*.+?\.csproj(?:\(\d+(?:,\d+)?\))?:\s*error\s*:\s*(.+)$') {
                $script:stepReportedError = $true
                Write-BuildLine ('ERROR: ' + $Matches[1]) 'Red' -SkipLog
            }
            else {
                $color = ''
                if ($line -match '(?i)(?:^|:\s*)error(?:\s+[A-Z]+\d+)?\s*:') {
                    $script:stepReportedError = $true
                    $color = 'Red'
                }
                elseif ($line -match '(?i)(?:^|:\s*)warning(?:\s+[A-Z]+\d+)?\s*:') { $color = 'Yellow' }
                Write-BuildLine $line $color -SkipLog
            }
        }
        $result = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previousPreference }
    Show-Console -Force
    if ($result -ne 0) { throw "$label failed (exit code $result)." }
}


function Write-Utf8([string]$path, [string]$content) {
    [IO.File]::WriteAllText($path, $content, [Text.UTF8Encoding]::new($false))
}
function Escape-MSBuild([string]$value) {
    $value.Replace('%','%25').Replace('$','%24').Replace('@','%40').Replace('(','%28').Replace(')','%29').Replace("'",'%27').Replace('*','%2A').Replace('?','%3F').Replace(';','%3B')
}
function CSharp-String([string]$value) {
    $result = [Text.StringBuilder]::new('"')
    foreach ($c in $value.ToCharArray()) {
        if ($c -eq '"') { [void]$result.Append('\"') }
        elseif ($c -eq '\') { [void]$result.Append('\\') }
        elseif ([int]$c -lt 32 -or [int]$c -gt 126) { [void]$result.Append(('\u{0:x4}' -f [int]$c)) }
        else { [void]$result.Append($c) }
    }
    [void]$result.Append('"')
    $result.ToString()
}
function Assert-SourceArchive([string]$path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('\','/')
            if (!$name -or $name.StartsWith('/') -or $name.Contains(':') -or $name.Split('/') -contains '..' -or $name.Split('/') -contains '.') { throw "Unsafe ZIP entry: $name" }
            if ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000) { throw "ZIP contains a symbolic link: $name" }
        }
    } finally { $zip.Dispose() }
}
function Check-PrivateConfig {
    if (!(Get-Command git -ErrorAction SilentlyContinue)) { return }
    $oldPreference = $ErrorActionPreference
    try { $ErrorActionPreference = 'Continue'; $inside = & git -C $root rev-parse --is-inside-work-tree 2>$null } finally { $ErrorActionPreference = $oldPreference }
    if ($LASTEXITCODE -ne 0 -or $inside -ne 'true') { return }
    $issues = @()
    foreach ($name in @('ModConfig.jsonc','ModConfig.json','ModConfig.props','.build/Config/ModConfig.generated.props')) {
        $tracked = & git -C $root ls-files -- $name
        if ($tracked) { $issues += "$name is tracked by Git; remove it from tracking without deleting the local file." }
        & git -C $root check-ignore --no-index -q -- $name
        if ($LASTEXITCODE -ne 0) { $issues += "Add $name to .gitignore." }
    }
    if ($issues.Count) { throw ("Private configuration check:`n  - " + ($issues -join "`n  - ")) }
}
function Read-Settings {
    $path = Join-Path $root 'ModConfig.jsonc'
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw 'Copy ModConfig.example.jsonc to ModConfig.jsonc and complete the settings.' }
    $raw = [IO.File]::ReadAllText($path)
    $raw = [regex]::Replace($raw, '"(?:\\.|[^"\\])*"|//[^\r\n]*|/\*[\s\S]*?\*/', [Text.RegularExpressions.MatchEvaluator]{ param($m) if ($m.Value.StartsWith('//') -or $m.Value.StartsWith('/*')) { return [regex]::Replace($m.Value,'[^\r\n]',' ') }; $m.Value })
    $c = ConvertFrom-Json $raw
    if ($c -isnot [pscustomobject]) { throw 'ModConfig.jsonc must contain a JSON object.' }
    $issues = @()
    foreach ($key in @('Mod name','Mod display name','Mod GUID','Mod version','Mod package name','Mod description','Valheim Path')) {
        if ($c.$key -isnot [string] -or [string]::IsNullOrWhiteSpace($c.$key)) { $issues += "$key is required." }
    }
    foreach ($key in @('Mod name','Mod GUID')) { if ($c.$key -and $c.$key -notmatch '^[A-Za-z][A-Za-z0-9_.-]*$') { $issues += "$key has invalid characters." } }
    if ($c.'Mod name' -notmatch '^[A-Za-z][A-Za-z0-9_]*$') { $issues += 'Mod name must start with a letter and use letters, digits, or underscores.' }
    if ($c.'Mod version' -notmatch '^\d+\.\d+\.\d+$') { $issues += 'Mod version must use X.Y.Z.' }
    if ($c.'Mod package name' -notmatch '^[A-Za-z0-9_]{1,128}$') { $issues += 'Mod package name must use letters, digits, or underscores.' }
    foreach ($key in @('Package dependencies','DLL references')) {
        if ($c.$key -isnot [array]) { $issues += "$key must be an array."; continue }
        foreach ($v in $c.$key) { if ($v -isnot [string] -or [string]::IsNullOrWhiteSpace($v)) { $issues += "$key contains an invalid entry." } }
    }
    foreach ($key in @('Mod website','Mod profile path','Gale executable path','Gale profile name')) { if ($null -ne $c.$key -and $c.$key -isnot [string]) { $issues += "$key must be a string." } }
    if ($issues.Count) { throw ($path + "`n  - " + ($issues -join "`n  - ")) }
    $c
}
function Resolve-LocalPath([string]$path) {
    if (![IO.Path]::IsPathRooted($path)) { $path = Join-Path $root $path }
    [IO.Path]::GetFullPath($path)
}
function Get-References($c) {
    $game = Resolve-LocalPath $c.'Valheim Path'
    $managed = Join-Path $game 'valheim_Data/Managed'
    $profile = if ($c.'Mod profile path') { Resolve-LocalPath $c.'Mod profile path' } else { $game }
    $core = Join-Path $profile 'BepInEx/core'
    $plugins = Join-Path $profile 'BepInEx/plugins'
    $issues = @(); $refs = @{}
    foreach ($pair in @(@($managed,'assembly_valheim.dll'),@($managed,'UnityEngine.dll'),@($managed,'UnityEngine.CoreModule.dll'),@($managed,'UnityEngine.PhysicsModule.dll'),@($core,'BepInEx.dll'),@($core,'0Harmony.dll'))) {
        $p = Join-Path $pair[0] $pair[1]
        if (!(Test-Path -LiteralPath $p -PathType Leaf)) { $issues += "Missing DLL: $p" } else { $refs[$pair[1]] = $p }
    }
    # Unity modules are game-provided compile-only references, never packaged.
    if (Test-Path -LiteralPath $managed -PathType Container) {
        foreach ($f in Get-ChildItem -LiteralPath $managed -File -Filter 'UnityEngine*.dll') { $refs[$f.Name] = $f.FullName }
    }
    $names = @($c.'DLL references') + @('Jotunn.dll') | Sort-Object -Unique
    $pluginFiles = @(); if (Test-Path -LiteralPath $plugins -PathType Container) { $pluginFiles = @(Get-ChildItem -LiteralPath $plugins -File -Recurse -Filter '*.dll') }
    foreach ($name in $names) {
        if ($name -notmatch '^[A-Za-z0-9_][A-Za-z0-9_. -]*\.dll$') { $issues += "DLL references expects filenames: $name"; continue }
        if ($refs.ContainsKey($name)) { continue }
        $matches = @($pluginFiles | Where-Object Name -ieq $name | ForEach-Object FullName)
        $p = Join-Path $managed $name
        if ($name -ine 'Jotunn.dll' -and (Test-Path -LiteralPath $p -PathType Leaf)) { $matches += $p }
        if ($matches.Count -eq 1) { $refs[$name] = $matches[0] }
        elseif ($matches.Count -gt 1) { $issues += "Multiple copies of ${name}: $($matches -join ' | ')" }
        elseif ($name -ine 'Jotunn.dll' -or $c.'DLL references' -icontains $name) { $issues += "Missing DLL reference: $name" }
    }
    if ($c.'Mod profile path' -and !(Test-Path -LiteralPath $plugins -PathType Container)) { $issues += "Missing plugins folder: $plugins" }
    if ($issues.Count) { throw ("ModConfig.jsonc`n  - " + ($issues -join "`n  - ")) }
    foreach ($name in ($refs.Keys | Sort-Object)) { Write-BuildLine "Reference: $name" }
    $refs
}
function Prepare-Compiler($c, $refs) {
    $generated = Join-Path $buildRoot 'Config'
    Assert-SafeDestination $generated
    [IO.Directory]::CreateDirectory($generated) | Out-Null
    $xml = [Xml.XmlDocument]::new()
    $projectNode = $xml.AppendChild($xml.CreateElement('Project'))
    $properties = $projectNode.AppendChild($xml.CreateElement('PropertyGroup'))
    foreach ($pair in @(@('AssemblyName',$c.'Mod name'),@('Version',$c.'Mod version'))) {
        $n = $properties.AppendChild($xml.CreateElement($pair[0])); $n.InnerText = Escape-MSBuild $pair[1]
    }
    $flag = $properties.AppendChild($xml.CreateElement('ModBuildConfigured')); $flag.InnerText = 'true'
    $items = $projectNode.AppendChild($xml.CreateElement('ItemGroup'))
    $identity = $items.AppendChild($xml.CreateElement('Compile')); $identity.SetAttribute('Include','$(MSBuildThisFileDirectory)ModIdentity.g.cs')
    foreach ($name in ($refs.Keys | Sort-Object)) {
        $ref = $items.AppendChild($xml.CreateElement('Reference')); $ref.SetAttribute('Include',[IO.Path]::GetFileNameWithoutExtension($name))
        $n = $ref.AppendChild($xml.CreateElement('HintPath')); $n.InnerText = Escape-MSBuild $refs[$name]
        $n = $ref.AppendChild($xml.CreateElement('Private')); $n.InnerText = 'false'
    }
    $props = Join-Path $generated 'ModConfig.generated.props'; Assert-SafeDestination $props; $xml.Save($props)
    $manifest = [ordered]@{name=$c.'Mod package name';version_number=$c.'Mod version';website_url=[string]$c.'Mod website';description=$c.'Mod description';dependencies=@($c.'Package dependencies')}
    $path = Join-Path $generated 'manifest.json'; Assert-SafeDestination $path; Write-Utf8 $path ($manifest | ConvertTo-Json -Depth 5)
}
function Write-Identity($c,[string]$configuration) {
    $fingerprint = if ($configuration -eq 'Debug') { [guid]::NewGuid().ToString() } else { 'release' }
    $constants = "internal const string Guid = $(CSharp-String $c.'Mod GUID'); internal const string Name = $(CSharp-String $c.'Mod display name'); internal const string Version = $(CSharp-String $c.'Mod version'); internal const string BuildFingerprint = $(CSharp-String $fingerprint);"
    $path = Join-Path $buildRoot 'Config/ModIdentity.g.cs'; Assert-SafeDestination $path
    Write-Utf8 $path "internal static class ModIdentity { $constants }`ninternal static class ModInfo { $constants }`n"
}
function Copy-Verified([string]$source,[string]$target) {
    $check = $target
    while ($check) { if ((Test-Path -LiteralPath $check) -and ((Get-Item -LiteralPath $check -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Refusing to overwrite linked path: $check" }; $check = [IO.Path]::GetDirectoryName($check) }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
    [IO.File]::Copy($source,$target,$true)
    if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $target).Hash) { throw "Copy verification failed: $target" }
}
function Copy-Assets([string]$destination) {
    $assets = Join-Path $root 'assets'
    if (Test-Path -LiteralPath $assets -PathType Container) {
        foreach ($file in @(Get-SourceFiles $assets)) { Copy-Verified $file.FullName (Join-Path $destination ('assets/' + $file.FullName.Substring($assets.Length + 1))) }
    }
}
function Deploy-Debug($c) {
    if (!$c.'Mod profile path') { Write-BuildLine 'No mod profile configured; skipping deployment.' 'Yellow'; return }
    $plugins = Join-Path (Resolve-LocalPath $c.'Mod profile path') 'BepInEx/plugins'
    $destination = Join-Path $plugins $c.'Mod name'
    $dll = $c.'Mod name' + '.dll'
    $bin = Join-Path $buildRoot 'bin/Debug/net48'
    $loose = Join-Path $plugins $dll
    if (Test-Path -LiteralPath $loose) {
        if ((Get-FileHash -LiteralPath $loose).Hash -ne (Get-FileHash -LiteralPath (Join-Path $bin $dll)).Hash) { throw "Existing loose DLL conflicts with deployment: $loose. Inspect and remove it manually." }
        Remove-Item -LiteralPath $loose
    }
    foreach ($name in @($dll,($c.'Mod name'+'.pdb'),($dll+'.mdb'))) {
        $source = Join-Path $bin $name
        if (Test-Path -LiteralPath $source -PathType Leaf) { Copy-Verified $source (Join-Path $destination $name) }
        elseif ($name -eq $dll) { throw "Build output missing: $source" }
    }
    Copy-Verified (Join-Path $buildRoot 'Config/manifest.json') (Join-Path $destination 'manifest.json')
    Copy-Assets $destination
    Write-BuildLine "Deployed: $destination" 'Green'
}
function Write-Archive([string]$stage,[string]$target) {
    Assert-SafeDestination $target
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
    $temp = $target + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.Compression.ZipFile]::CreateFromDirectory($stage,$temp,[IO.Compression.CompressionLevel]::Optimal,$false)
        $archive = [IO.Compression.ZipFile]::OpenRead($temp)
        try { foreach ($entry in $archive.Entries) { $stream = $entry.Open(); try { $stream.CopyTo([IO.Stream]::Null) } finally { $stream.Dispose() } } } finally { $archive.Dispose() }
        if ([IO.File]::Exists($target)) {
            $backup = $temp + '.bak'
            [IO.File]::Replace($temp,$target,$backup)
            [IO.File]::Delete($backup)
        } else { [IO.File]::Move($temp,$target) }
        Write-BuildLine "ZIP: $target" 'Green'
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
}
function Package-Release($c) {
    $stage = Join-Path $buildRoot ('Package_' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    try {
        $dll = $c.'Mod name' + '.dll'
        $pluginStage = Join-Path $stage 'plugins'
        Copy-Verified (Join-Path $buildRoot "bin/Release/net48/$dll") (Join-Path $pluginStage $dll)
        foreach ($name in @('README.md','icon.png','CHANGELOG.md')) {
            $p = Join-Path $root $name
            if (Test-Path -LiteralPath $p -PathType Leaf) { Copy-Verified $p (Join-Path $stage $name) }
            elseif ($name -ne 'CHANGELOG.md') { throw "Release requires $name" }
        }
        Copy-Verified (Join-Path $buildRoot 'Config/manifest.json') (Join-Path $stage 'manifest.json')
        Copy-Assets $pluginStage
        Write-Archive $stage (Join-Path $root ('Releases/' + $c.'Mod package name' + '-' + $c.'Mod version' + '.zip'))
    } finally { Remove-Item -LiteralPath $stage -Recurse -Force }
    $stage = Join-Path $buildRoot ('SourcePackage_' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    try {
        foreach ($file in @(Get-SourceFiles $root)) {
            $relative = $file.FullName.Substring($root.Length + 1)
            if ($relative -match '^ModConfig\.example\.(jsonc|json)$' -or $relative -match '^tools[\\/](config\.py|deploy\.py|release\.py|launch\.py|extract\.ps1|show_log\.ps1)$') { continue }
            Copy-Verified $file.FullName (Join-Path $stage $relative)
        }
        $example = [ordered]@{}
        foreach ($key in @('Mod name','Mod display name','Mod GUID','Mod version','Mod package name','Mod description','Mod website','Package dependencies','DLL references')) { $example[$key] = $c.$key }
        $example['Valheim Path'] = ''; $example['Mod profile path'] = ''
        Write-Utf8 (Join-Path $stage 'ModConfig.example.jsonc') ($example | ConvertTo-Json -Depth 5)
        Write-Archive $stage (Join-Path $root ('Releases/' + $c.'Mod name' + '_FullSource.zip'))
    } finally { Remove-Item -LiteralPath $stage -Recurse -Force }
}
function Launch-Gale($c) {
    if (!$c.'Mod profile path') { return }
    $profile = Resolve-LocalPath $c.'Mod profile path'
    $name = if ($c.'Gale profile name') { $c.'Gale profile name' } else { Split-Path $profile -Leaf }
    $exe = $c.'Gale executable path'
    if (!$exe) {
        $cmd = Get-Command gale.exe -ErrorAction SilentlyContinue
        if ($cmd) { $exe = $cmd.Source }
        else { $exe = @((Join-Path $env:LOCALAPPDATA 'Programs/gale/gale.exe'),(Join-Path $env:LOCALAPPDATA 'gale/gale.exe'),(Join-Path $env:ProgramFiles 'Gale/Gale.exe')) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1 }
    }
    if (!$exe -or !(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Gale executable not found. Set Gale executable path in ModConfig.jsonc.' }
    Write-BuildLine "Launching Gale profile: $name"
    & $exe --game valheim --profile $name --launch
}
try {
    if (!(Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install .NET SDK 8 or newer.' }
    $sdks = @(& dotnet --list-sdks)
    if ($LASTEXITCODE -ne 0 -or !($sdks | Where-Object { $_ -match '^(8|9|[1-9][0-9]+)\.' })) { throw 'Install .NET SDK 8 or newer.' }
    $env:MSBUILDDISABLENODEREUSE = '1'
    Set-Location -LiteralPath $root
    $buildRoot = Join-Path $root '.build'
    Assert-SafeDestination $buildRoot
    [IO.Directory]::CreateDirectory($buildRoot) | Out-Null
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))).Replace('-','') } finally { $hash.Dispose() }
    $mutex = [Threading.Mutex]::new($false, ('Local\ProjectBuild_' + $key))
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Another build is running for this project.' }
    $logPath = Join-Path $buildRoot 'Build.log'; Assert-SafeDestination $logPath
    $script:log = [IO.StreamWriter]::new($logPath,$false,[Text.UTF8Encoding]::new($false)); $script:log.AutoFlush = $true
    try { $script:interactive = ![Console]::IsOutputRedirected -and [Console]::WindowHeight -ge 8 -and [Console]::WindowWidth -ge 25 } catch { $script:interactive = $false }
    if ($script:interactive) { Clear-Host }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $project = Find-Project $root
    if ($project.DirectoryName -ine $root) { throw 'Place build.cmd beside the project file.' }
    Check-PrivateConfig
    $c = Read-Settings
    $refs = Get-References $c
    Prepare-Compiler $c $refs
    if ([IO.File]::ReadAllText($project.FullName) -notmatch 'ModConfig\.generated\.props') { throw 'Replace the contents of the project file with the unified ModTemplate.csproj before building.' }
    $inputPath = $env:BUILD_LAUNCHER_INPUT
    if (!$inputPath) { $latest = Get-ChildItem -LiteralPath $root -File -Filter '*FullSource*.zip' | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1; if ($latest) { $inputPath = $latest.FullName } }
    if ($inputPath) {
        $inputFile = Get-Item -LiteralPath $inputPath
        if ($inputFile.Extension -ieq '.csproj') { if ($inputFile.DirectoryName -ine $root) { throw 'Project must be beside build.cmd.' }; $project = $inputFile }
        elseif ($inputFile.Extension -ieq '.zip') {
            $testRoot = Join-Path $buildRoot 'Tests'; Assert-SafeDestination $testRoot; [IO.Directory]::CreateDirectory($testRoot) | Out-Null
            $work = Join-Path $testRoot ('ModBuildTester_' + [guid]::NewGuid().ToString('N')); [IO.Directory]::CreateDirectory($work) | Out-Null
            Assert-SourceArchive $inputFile.FullName
            Expand-Archive -LiteralPath $inputFile.FullName -DestinationPath $work
            $incoming = Find-Project $work
            if (!(Test-Path -LiteralPath (Join-Path $incoming.DirectoryName 'src') -PathType Container)) { throw 'Expected a full-source ZIP containing src/.' }
            # Compile the incoming source using the canonical project before replacing local files.
            $null = @(Get-SourceFiles $incoming.DirectoryName)
            $stageProject = Join-Path $incoming.DirectoryName $project.Name
            Copy-Item -LiteralPath $project.FullName -Destination $stageProject -Force
            Write-Identity $c 'Debug'
            $stageConfig = Join-Path $incoming.DirectoryName '.build/Config'
            [IO.Directory]::CreateDirectory($stageConfig) | Out-Null
            foreach ($file in @('ModConfig.generated.props','ModIdentity.g.cs')) { Copy-Verified (Join-Path $buildRoot "Config/$file") (Join-Path $stageConfig $file) }
            $script:stepNumber=0; $script:stepCount=1
            Run-Step 'Test incoming source' @('build',$stageProject,'-c','Debug','-nologo')
            $backup = Join-Path $buildRoot ('SourceBackups/' + [guid]::NewGuid().ToString('N'))
            Assert-SafeDestination $backup
            Apply-Source $incoming.DirectoryName $backup
        } else { throw 'Drag a full-source ZIP or .csproj onto build.cmd.' }
    }
    Write-BuildLine "Project: $($project.Name)" '' 'Project'
    foreach ($name in @('README.md','icon.png')) { if (!(Test-Path -LiteralPath (Join-Path $root $name) -PathType Leaf)) { throw "Release requires $name" } }
    $script:stepNumber=0; $script:stepCount=4
    Run-Step 'Clean Debug' @('clean',$project.FullName,'-c','Debug','-nologo')
    Prepare-Compiler $c $refs
    Write-Identity $c 'Debug'
    Run-Step 'Build Debug' @('build',$project.FullName,'-c','Debug','-nologo')
    Deploy-Debug $c
    Run-Step 'Clean Release' @('clean',$project.FullName,'-c','Release','-nologo')
    Prepare-Compiler $c $refs
    Write-Identity $c 'Release'
    Run-Step 'Build Release' @('build',$project.FullName,'-c','Release','-nologo')
    Package-Release $c
    $exitCode=0
    Write-BuildLine 'BUILD SUCCEEDED' 'Green'
    Show-Console -Force
    if ($script:interactive -and $c.'Mod profile path') {
        Write-Host 'Press L to launch Valheim through Gale, or Enter to finish.'
        if ([Console]::ReadKey($true).Key -eq [ConsoleKey]::L) { try { Launch-Gale $c } catch { Write-BuildLine ('Launch failed: '+$_.Exception.Message) 'Yellow' } }
    }
} catch { Write-BuildLine ('ERROR: '+$_.Exception.Message) 'Red' }
finally {
    if ($work) { try { Remove-Extraction $work } catch { Write-BuildLine ('Temporary cleanup failed: '+$_.Exception.Message) 'Yellow' } }
    Show-Console -Force
    if ($script:log) { $script:log.Dispose() }
    if ($locked) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
}
exit $exitCode
