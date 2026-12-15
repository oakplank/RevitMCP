# Preview a typed sample. Only -ReviewBuild can request a separate in-Revit approval.
[CmdletBinding()]
param(
    [ValidateRange(1,2147483647)][int] $RevitProcessId,
    [ValidateSet('2025','2027')][string] $Year = '2027',
    [ValidateSet('Cedar-Walk','Alder-Bend','Fixture-Check','Juniper')][string] $Example = 'Cedar-Walk',
    [string] $OutputDirectory,
    [string] $DoorFamily,
    [string] $WindowFamily,
    [switch] $ReviewBuild
)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
$source = Join-Path $PSScriptRoot "Examples\$Example.json"
$plan = Get-Content -LiteralPath $source -Raw -Encoding UTF8 | ConvertFrom-Json
if ($Year -eq '2025' -and $Example -eq 'Juniper') {
    throw 'Juniper requires Revit 2027 for wall attachment. Use Alder-Bend on 2025.'
}
$exe = Join-Path $env:LOCALAPPDATA "RevitMCP\$Year\RevitMCP.exe"
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Install RevitMCP for Revit $Year first." }
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $env:TEMP ("RevitMCP-{0}-{1}" -f $Example, [guid]::NewGuid().ToString('N'))
}
$folder = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
Write-Host "Review files in $folder"

$flags = if ($RevitProcessId) { "--stdio --no-code --pid $RevitProcessId" } else { '--stdio --no-code' }
$start = [Diagnostics.ProcessStartInfo]::new($exe, $flags)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.StandardOutputEncoding = $utf8
$client = [Diagnostics.Process]::Start($start)
$writer = [IO.StreamWriter]::new($client.StandardInput.BaseStream, $utf8)
$writer.AutoFlush = $true
$script:sequence = 0

function Invoke-McpRequest([string]$Method, [hashtable]$Parameters) {
    $script:sequence++
    $request = @{ jsonrpc = '2.0'; id = $script:sequence; method = $Method; params = $Parameters }
    $writer.WriteLine(($request | ConvertTo-Json -Depth 30 -Compress))
    $read = $client.StandardOutput.ReadLineAsync()
    if (!$read.Wait(180000)) { throw 'No reply in three minutes. Inspect Revit. Do not repeat an uncertain edit.' }
    if (!$read.Result) { throw 'The MCP server disconnected. Check the selected process and open project.' }
    $rpc = $read.Result | ConvertFrom-Json
    if ($rpc.error) { throw $rpc.error.message }
    if ($rpc.id -ne $script:sequence) { throw 'Unexpected response ID.' }
    return $rpc.result
}

function Invoke-RevitTool([string]$Name, [hashtable]$Arguments = @{}) {
    $result = Invoke-McpRequest 'tools/call' @{name=$Name; arguments=$Arguments}
    $data = $result.structuredContent
    if ($result.isError) { throw "$Name failed. $($result.content[0].text)" }
    if (!$data) { throw "Missing structured result from $Name." }
    $i = 0
    foreach ($item in $result.content) {
        if ($item.type -ne 'image') { continue }
        $label = $data.captures[$i].view
        if ($label -cnotmatch '^(active|3d|cutaway|plan_check|(plan|cutaway)_([1-9]|1[0-2]))$' -or $item.mimeType -ne 'image/png') {
            throw 'Unexpected image metadata.'
        }
        if ($data.mode -eq 'commit') { $label = "built-$label" }
        [IO.File]::WriteAllBytes((Join-Path $folder "$label.png"), [Convert]::FromBase64String($item.data))
        $i++
    }
    return $data
}

function Get-BlankState {
    $doc = Invoke-RevitTool 'get_revit_project_info'
    $view = (Invoke-RevitTool 'get_active_view_info').view
    if (!$doc.document_id -or ($RevitProcessId -and $doc.document_id -notlike "$RevitProcessId-*") -or $doc.file_path -or
        $doc.is_family_document -or $doc.is_read_only -or $view.view_type -ne 'FloorPlan') {
        throw 'Open a new, unsaved project with an active floor plan.'
    }
    $levels = (Invoke-RevitTool 'list_levels').levels
    $level = $levels | Where-Object { $_.id -eq $view.level_id }
    if (!$level -or [Math]::Abs($level.project_elevation_ft) -gt 0.000001) {
        throw 'Select the floor plan at project elevation zero.'
    }
    $categories = 'OST_Walls','OST_Doors','OST_Windows','OST_Floors','OST_Roofs','OST_PlumbingFixtures','OST_Rooms','OST_GenericModel'
    foreach ($category in $categories) {
        $count = (Invoke-RevitTool 'filter_elements' @{category_name=$category; limit=1}).total
        if ($count -ne 0) { throw "Expected zero $category instances. Found $count." }
    }
    return [ordered]@{
        document = $doc.document_id; title = $doc.document_title; build = $doc.revit_build; view = $view.id
        level = $level.id; levels = $levels; empty_categories = $categories
        views = (Invoke-RevitTool 'list_views' @{limit=1}).total
        types = (Invoke-RevitTool 'list_family_types' @{category_names=$categories[0..5]; limit=1}).total
    }
}

try {
    $null = Invoke-McpRequest 'initialize' @{
        protocolVersion='2025-11-25'; capabilities=@{}; clientInfo=@{name='RevitMCP preview check';version='1.0'}
    }
    $writer.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $before = Get-BlankState
    $check = Invoke-RevitTool 'check_house_plan' @{plan=$plan}
    $match = Invoke-RevitTool 'match_house_types' @{plan_token=$check.plan_token}
    if ($match.document_id -ne $before.document) { throw 'The active project changed.' }
    $types = @{}
    foreach ($group in $match.matches) {
        if ($Example -eq 'Fixture-Check' -and $group.kind -eq 'toilet') {
            $wc = @($group.candidates | Where-Object {
                $_.family -eq 'Water Closet - Flush Tank' -and $_.name -eq 'Private - 1.6 gpf' -and $_.placement -eq 'OneLevelBased'
            })
            if ($wc.Count -ne 1) { throw 'Use the English Imperial Multi-discipline template with the flush tank family.' }
            foreach ($mark in $group.marks) { $types[$mark] = $wc[0].type_id }
            continue
        }
        $family = switch ($group.kind) {
            'door' { $DoorFamily }
            'window' { $WindowFamily }
            default { throw "Unexpected requirement $($group.kind)." }
        }
        if (!$family) {
            $family = if ($group.kind -eq 'door') { 'Door-Passage-Single-Flush' } else { 'Window-Fixed' }
            $names = $family, "M_$family"
        } else { $names = @($family) }
        $candidate = $group.candidates | Where-Object { $_.family -in $names } | Select-Object -First 1
        if (!$candidate) { throw "No candidate for $family. Check the template or specify a matching family." }
        foreach ($mark in $group.marks) { $types[$mark] = $candidate.type_id }
    }
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $request = @{
            plan_token=$check.plan_token; type_ids=$types
            mode='preview'; capture='review'; pixel_size=1440
        }
        if (!$plan.stories) { $request.level_id = $before.level }
        $expectedViews = 1 + 2 * [Math]::Max(1, [int]$plan.stories.Count)
        $preview = Invoke-RevitTool 'build_house' $request
        $clock.Stop()
        $ticket = $preview.preview_token
        $preview.PSObject.Properties.Remove('preview_token')
        [IO.File]::WriteAllText((Join-Path $folder 'readback.json'), ($preview | ConvertTo-Json -Depth 30), $utf8)
        if ($preview.transaction -ne 'RolledBack' -or $preview.mode -ne 'preview' -or
            $preview.deleted_count -ne 0 -or $preview.captures.Count -ne $expectedViews) { throw 'Unexpected preview result. Inspect Revit.' }
        if ($Example -eq 'Juniper') {
            $eaves = @($preview.result.elements | Where-Object kind -eq 'roof')
            $stair = ($preview.result.elements | Where-Object source_id -eq 'ST1').measurements
            if ($stair.risers -ne 18 -or $stair.treads -ne 17 -or !$stair.guard_id -or
                [Math]::Abs($stair.width_ft - 4) -gt 0.003281 -or [Math]::Abs($stair.top_ft - 10) -gt 0.003281) {
                throw 'Unexpected stair run, landing or guard.'
            }
            $main = ($eaves | Where-Object source_id -eq 'Main').measurements
            $entry = ($eaves | Where-Object source_id -eq 'Entry').measurements
            if ($preview.result.stories.Count -ne 2 -or $preview.result.assemblies.Count -ne 5 -or
                [Math]::Abs($main.rise_ft - 8.25) -gt 0.003281 -or [Math]::Abs($entry.rise_ft - 1) -gt 0.003281) {
                throw 'Unexpected story count, assembly count or roof rise.'
            }
        }
        $doors = @($preview.result.elements | Where-Object kind -eq 'door')
        if ($doors.Count -ne $plan.doors.Count -or
            @($doors | Where-Object { $_.measurements.evidence -ne 'plan_arc_and_axes' }).Count) {
            throw 'Missing visible door arcs. Inspect the template and family.'
        }
        if ($Example -eq 'Fixture-Check') {
            $axes = @{ SOUTH=@(1,0); WEST=@(0,-1); NORTH=@(-1,0); EAST=@(0,1) }
            foreach ($fixture in $plan.fixtures) {
                $m = ($preview.result.elements | Where-Object source_id -eq $fixture.id).measurements
                $axis = $axes[$fixture.id]
                if ($m.evidence -ne 'calibrated_facing_axis' -or $m.type_id -ne $types[$fixture.id] -or
                    [Math]::Abs($m.facing_axis[0] - $axis[0]) -gt 0.0001 -or [Math]::Abs($m.facing_axis[1] - $axis[1]) -gt 0.0001 -or
                    [Math]::Abs($m.insertion_ft[0]*12 - $fixture.point[0]) -gt 0.001 -or
                    [Math]::Abs($m.insertion_ft[1]*12 - $fixture.point[1]) -gt 0.001) {
                    throw "Unexpected family, origin or axis for $($fixture.id)."
                }
            }
            Write-Host 'Four family axes and positions matched. Check active.png for four bowls facing inwards.'
        }
        Write-Host "$($preview.result.elements.Count) measured items, $($doors.Count) visible door arcs, $($clock.ElapsedMilliseconds) ms including images."
    } finally {
        $after = Get-BlankState
        if (($before | ConvertTo-Json -Depth 10) -cne ($after | ConvertTo-Json -Depth 10)) {
            throw 'Document, view, levels or counts changed. Inspect the project.'
        }
        $evidence = @{ before=$before; after=$after; plan_sha256=(Get-FileHash -LiteralPath $source).Hash; type_ids=$types }
        [IO.File]::WriteAllText((Join-Path $folder 'rollback.json'), ($evidence | ConvertTo-Json -Depth 10), $utf8)
        Write-Host 'Confirmed empty categories, unchanged levels and matching view and type counts.'
    }
    if ($ReviewBuild) {
        if (!$ticket -or $ticket.Length -ne 64) { throw 'No reviewable preview was returned.' }
        $request = & "$PSScriptRoot\Review-House.ps1" -Folder $folder -Project $before.title -Example $Example
        if ($request -ne $true) { Write-Host 'Preview closed. No build requested.'; return }
        $now = Get-BlankState
        if (($before | ConvertTo-Json -Depth 10) -cne ($now | ConvertTo-Json -Depth 10)) {
            throw 'The project or view changed. No build requested.'
        }
        Write-Host 'Review the plan in Revit. Click Build house within two minutes to keep it.'
        $built = Invoke-RevitTool 'build_house' @{ mode='commit'; preview_token=$ticket }
        if ($built.mode -ne 'commit' -or $built.transaction -ne 'Committed') {
            throw 'Build not confirmed. Check the model before doing anything else.'
        }
        Write-Host "Built $Example in $($before.title). The project is unsaved. Use Undo once to remove the house."
        [IO.File]::WriteAllText((Join-Path $folder 'built.json'), ($built | ConvertTo-Json -Depth 30), $utf8)
    }
} finally {
    $writer.Dispose()
    $null = $client.WaitForExit(3000)
    $client.Dispose()
}
