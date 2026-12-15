# Run the actual setup executable against a disposable profile. Never load Revit.
[CmdletBinding()]
param(
    [ValidateSet('2025', '2027')][string]$Year = '2027',
    [string]$Setup
)

$ErrorActionPreference = 'Stop'
$installer = if ($Year -eq '2025') { 'RevitMCP-2025-Setup.exe' } else { 'RevitMCP-Setup.exe' }
$server = if ($Year -eq '2025') { 'revitmcp-native-2025' } else { 'revitmcp-native' }
$tfm = if ($Year -eq '2025') { 'net8.0' } else { 'net10.0' }
if (!$Setup) { $Setup = "$PSScriptRoot\..\dist\$installer" }
$Setup = (Get-Item -LiteralPath $Setup).FullName
$scratch = Join-Path $PSScriptRoot 'Installer\obj'
$name = 'test-' + [Guid]::NewGuid().ToString('N')
$work = (New-Item -ItemType Directory -Path (Join-Path $scratch $name)).FullName
$root = "$work\Profile A & B"
$app = "$root\LocalAppData\RevitMCP\$Year"
$manifest = "$root\AppData\Autodesk\Revit\Addins\$Year\RevitMCP.addin"

function Invoke-IsolatedSetup([string]$Action, [int]$Expected = 0) {
    $options = @{
        FilePath = $Setup
        ArgumentList = @($Action, '--root', ('"' + $root + '"'))
        WindowStyle = 'Hidden'
        RedirectStandardOutput = "$work\output"
        RedirectStandardError = "$work\error"
    }
    $process = Start-Process @options -Wait -PassThru
    if ($process.ExitCode -ne $Expected) {
        throw "$Action returned $($process.ExitCode), expected $Expected. $(Get-Content -LiteralPath "$work\error")"
    }
}

function Test-InstalledPlan($Entry, [string[]]$Handshake) {
    # Keep stdin open until the drawing finishes. Closing it cancels an active MCP request.
    $start = [Diagnostics.ProcessStartInfo]::new($Entry.command, ($Entry.args -join ' '))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $true
    $bridge = [Diagnostics.Process]::Start($start)
    try {
        $bridge.StandardInput.WriteLine($Handshake[0])
        $read = $bridge.StandardOutput.ReadLineAsync()
        if (!$read.Wait(10000) -or ($read.Result | ConvertFrom-Json).id -ne 1) { throw 'MCP initialization failed.' }
        $bridge.StandardInput.WriteLine($Handshake[1])
        $plan = Get-Content -LiteralPath "$PSScriptRoot\Examples\Juniper.json" -Encoding UTF8 -Raw | ConvertFrom-Json
        $call = @{ jsonrpc = '2.0'; id = 2; method = 'tools/call'; params = @{
            name = 'bim_plans'; arguments = @{ operation = 'check_house_plan'; input = @{ plan = $plan } }
        }}
        $bridge.StandardInput.WriteLine(($call | ConvertTo-Json -Depth 40 -Compress))
        $read = $bridge.StandardOutput.ReadLineAsync()
        if (!$read.Wait(15000)) { throw 'MCP plan check timed out.' }
        $reply = $read.Result | ConvertFrom-Json
        $data = $reply.result.structuredContent
        $image = $reply.result.content | Where-Object type -eq 'image'
        $counts = $data.report.counts
        if ($reply.id -ne 2 -or $reply.result.isError -or !$data.plan_token -or
            $data.report.stories.Count -ne 2 -or $data.report.stories[1].elevation -ne 10 -or
            $counts.stairs -ne 1 -or $counts.roofs -ne 2 -or $counts.walls -ne 10 -or $counts.doors -ne 3 -or
            $image.mimeType -ne 'image/png' -or $image.data -notlike 'iVBORw0KGgo*') {
            throw "Installed bridge failed the Juniper check. $($data.error)"
        }
        $bridge.StandardInput.Close()
        if (!$bridge.WaitForExit(5000) -or $bridge.ExitCode) { throw 'The installed bridge did not exit cleanly.' }
        Write-Output 'Installed MCP bridge checked both Juniper floors and returned a PNG.'
    } finally {
        if (!$bridge.HasExited) { $bridge.Kill() }
        $bridge.Dispose()
    }
}

try {
    Invoke-IsolatedSetup --install
    $expected = @(
        'RevitMCP.exe', 'RevitMCP.dll', 'RevitMCP.deps.json', 'RevitMCP.runtimeconfig.json',
        'RevitMCP.Addin.dll', 'RevitMCP.Addin.deps.json', 'RevitMCP.installed',
        'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll',
        'LICENSE.md', 'THIRD-PARTY-NOTICES.txt'
    )
    $installed = Get-ChildItem -LiteralPath $app -Force
    if (Compare-Object $expected $installed.Name) { throw 'Unexpected payload.' }
    $sample = [IO.File]::ReadAllBytes("$PSScriptRoot\Examples\Alder-Bend.json")
    $addinBytes = [IO.File]::ReadAllBytes("$app\RevitMCP.Addin.dll")
    # This checks the packaged resource without loading a Revit assembly in PowerShell.
    $bytes = [Text.Encoding]::GetEncoding(28591)
    if (!$bytes.GetString($addinBytes).Contains($bytes.GetString($sample))) { throw 'Missing or stale Alder Bend drawing.' }
    $xml = [xml](Get-Content -LiteralPath $manifest -Raw)
    $addin = $xml.RevitAddIns.AddIn
    if ($addin.Assembly -ne "$app\RevitMCP.Addin.dll" -or $addin.Type -ne 'Application' -or
        $addin.AddInId -ne '79D3016A-CE09-4D83-AEA5-80D8C1061E44' -or $addin.VendorId -ne 'RVMC' -or
        $addin.FullClassName -ne 'RevitMCP.Addin.App' -or $addin.AllowLoadingIntoExistingSession -ne 'Yes' -or
        ($Year -eq '2027' -and $xml.RevitAddIns.ManifestSettings.UseRevitContext -ne 'False') -or
        ($Year -eq '2025' -and $xml.RevitAddIns.ManifestSettings)) { throw 'Wrong manifest.' }

    $runtime = (Get-Content -LiteralPath "$app\RevitMCP.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
    if ($runtime.tfm -ne $tfm) { throw "Unexpected framework for Revit $Year." }
    $config = (Get-Content -LiteralPath "$work\output" -Raw | ConvertFrom-Json).mcpServers.$server
    if ($config.command -ne "$app\RevitMCP.exe" -or ($config.args -join ' ') -ne '--stdio --no-code --compact') {
        throw 'Wrong MCP client config.'
    }
    $bridgeConfig = (& $config.command --config | ConvertFrom-Json).mcpServers.$server
    if ($bridgeConfig.command -ne $config.command -or ($bridgeConfig.args -join ' ') -ne '--stdio --no-code --compact') {
        throw 'Bridge and setup configs disagree.'
    }
    Invoke-IsolatedSetup --verify

    $requests = @(
        '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"setup-test","version":"1"}}}'
        '{"jsonrpc":"2.0","method":"notifications/initialized"}'
        '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
    )
    Test-InstalledPlan $config $requests
    $flags = $config.args
    $disabled = '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"execute_revit_code","arguments":{}}}'
    $responses = ($requests + @($disabled)) | & $config.command @flags | ConvertFrom-Json
    $defaults = ($responses | Where-Object id -eq 2).result.tools.name
    if ($LASTEXITCODE -or 'bim_elements' -notin $defaults -or 'build_house' -notin $defaults -or
        'execute_revit_code' -in $defaults -or ($responses | Where-Object id -eq 3).error.code -ne -32602) {
        throw 'The default connection must allow house modeling and reject C#.'
    }
    $enabled = (& $config.command --config --allow-code --direct | ConvertFrom-Json).mcpServers.$server
    if (($enabled.args -join ' ') -ne '--stdio --allow-code') { throw 'Explicit C# connection lost its flags.' }
    $flags = $enabled.args
    $review = $requests | & $config.command @flags | ConvertFrom-Json
    $reviewNames = ($review | Where-Object id -eq 2).result.tools.name
    if ($LASTEXITCODE -or 'execute_revit_code' -notin $reviewNames -or 'build_house' -notin $reviewNames -or
        'summarize_elements' -notin $reviewNames) { throw 'C# access or direct BIM tools missing.' }
    foreach ($conflict in '--read-only', '--no-code') {
        $invalid = Start-Process -FilePath $config.command -ArgumentList @('--config', $conflict, '--allow-code') -Wait -PassThru -WindowStyle Hidden -RedirectStandardError "$work\conflict"
        if ($invalid.ExitCode -ne 1) { throw 'Conflicting access flags were accepted.' }
    }
    Write-Output "Default compact connection listed $($defaults.Count) tools and rejected code. Reviewed C# is available separately."

    $responses = $requests | & $config.command --stdio | ConvertFrom-Json
    $tools = ($responses | Where-Object id -eq 2).result.tools
    if ($LASTEXITCODE -or 'get_revit_project_info' -notin $tools.name -or 'build_alder_bend' -in $tools.name -or
        (Compare-Object $tools.name $reviewNames)) {
        throw 'Installed bridge failed or exposed the local sample command to MCP.'
    }
    Write-Output "Revit $Year ($tfm) installed $(($installed | Measure-Object Length -Sum).Sum) bytes. Listed $($tools.Count) MCP tools."
    $compact = (& $config.command --config --compact --read-only --pid 123 | ConvertFrom-Json).mcpServers.$server
    if ($compact.command -ne $config.command -or ($compact.args -join ' ') -ne '--stdio --pid 123 --read-only --compact') {
        throw 'Compact connection lost its flags.'
    }
    $flags = $compact.args
    $replies = ($requests + @(
        '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"bim_schedules","arguments":{"operation":"get_schedule_rows","help":true}}}'
        '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"bim_elements","arguments":{"operation":"execute_revit_code"}}}'
    )) | & $compact.command @flags | ConvertFrom-Json
    $names = ($replies | Where-Object id -eq 2).result.tools.name
    $help = ($replies | Where-Object id -eq 3).result.structuredContent.operations
    if ($LASTEXITCODE -or 'execute_revit_code' -in $names -or 'build_house' -in $names -or
        'get_schedule_rows' -in $names -or 'bim_schedules' -notin $names -or
        $help.Count -ne 1 -or $help[0].operation -ne 'get_schedule_rows' -or
        !(($replies | Where-Object id -eq 4).result.isError)) { throw 'Compact discovery or read-only isolation failed.' }
    Write-Output "Compact read-only mode listed $($names.Count) tools and returned only the requested schema."

    $other = "$app\keep.me"
    $settings = "$root\LocalAppData\RevitMCP\mcp.json"
    [IO.File]::WriteAllText($other, 'keep')
    [IO.File]::WriteAllText($settings, 'original')
    [IO.File]::WriteAllText("$app\LICENSE.md", 'old version')
    Invoke-IsolatedSetup --verify 1
    $lock = [IO.File]::Open($addin.Assembly, 'Open', 'Read', 'None')
    try {
        Invoke-IsolatedSetup --install 1
        Invoke-IsolatedSetup --uninstall 1
    }
    finally { $lock.Dispose() }
    $file = Get-Item -LiteralPath "$app\THIRD-PARTY-NOTICES.txt"
    $file.IsReadOnly = $true
    try { Invoke-IsolatedSetup --install 1 }
    finally { $file.IsReadOnly = $false }
    if (!(Test-Path -LiteralPath $manifest) -or [IO.File]::ReadAllText("$app\LICENSE.md") -ne 'old version') {
        throw 'A blocked update or uninstall changed files.'
    }
    Remove-Item -LiteralPath $manifest
    Invoke-IsolatedSetup --verify 1
    Invoke-IsolatedSetup --install
    if (!(Test-Path -LiteralPath $manifest) -or [IO.File]::ReadAllText("$app\LICENSE.md") -eq 'old version') {
        throw 'Repair failed.'
    }
    Invoke-IsolatedSetup --verify
    $bridgeDll = "$app\RevitMCP.dll"
    $bytes = [IO.File]::ReadAllBytes($bridgeDll)
    $bytes[-1] = $bytes[-1] -bxor 1
    [IO.File]::WriteAllBytes($bridgeDll, $bytes)
    Invoke-IsolatedSetup --verify 1
    Invoke-IsolatedSetup --install
    Invoke-IsolatedSetup --verify
    Invoke-IsolatedSetup --uninstall
    Invoke-IsolatedSetup --verify 1
    Invoke-IsolatedSetup --uninstall
    if ((Test-Path -LiteralPath $manifest) -or ((Get-ChildItem -LiteralPath $app -Force).Name -join ',') -ne 'keep.me' -or
        [IO.File]::ReadAllText($other) -ne 'keep' -or [IO.File]::ReadAllText($settings) -ne 'original') {
        throw 'Uninstall did not preserve unrelated files.'
    }

    $root = "$work\Other profile"
    $app = "$root\LocalAppData\RevitMCP\$Year"
    $manifest = "$root\AppData\Autodesk\Revit\Addins\$Year\RevitMCP.addin"
    $null = New-Item -ItemType Directory -Path $app, (Split-Path -Parent $manifest)
    [IO.File]::WriteAllText($manifest, '<OtherAddIn/>')
    Invoke-IsolatedSetup --install 1
    Invoke-IsolatedSetup --uninstall 1
    if ([IO.File]::ReadAllText($manifest) -ne '<OtherAddIn/>') { throw 'Changed another manifest.' }
    Remove-Item -LiteralPath $manifest
    [IO.File]::WriteAllText("$app\RevitMCP.exe", 'unrelated')
    Invoke-IsolatedSetup --install 1
    if ([IO.File]::ReadAllText("$app\RevitMCP.exe") -ne 'unrelated') { throw 'Changed an unrelated file.' }
    Write-Output 'Passed setup, locked files, repair, upgrade, uninstall and collision checks.'
}
finally {
    $folder = Get-Item -LiteralPath $work
    if ($folder.Parent.FullName -eq $scratch -and $folder.Name -eq $name -and
        !($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force
    }
}
