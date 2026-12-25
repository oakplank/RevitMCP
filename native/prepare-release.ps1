# Stage both installers from one clean native source archive.
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist'),
    [string]$Dotnet8 = "$env:ProgramW6432\dotnet\dotnet.exe",
    [string]$Dotnet10 = 'dotnet',
    [string]$Revit2025 = "$env:ProgramW6432\Autodesk\Revit 2025",
    [string]$Revit2027 = "$env:ProgramW6432\Autodesk\Revit 2027",
    [ValidateRange(1,9999)][int]$Candidate = 1,
    [string]$CertificateThumbprint,
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$props = [xml](Get-Content -LiteralPath "$PSScriptRoot\Directory.Build.props" -Raw)
$version = [version]$props.Project.PropertyGroup.Version
$dist = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$destination = Join-Path $dist "RevitMCP-$version-rc.$Candidate"
if (Test-Path -LiteralPath $destination) { throw "Candidate already exists. Increase -Candidate to keep $destination." }
$targets = @(
    @{ Year = '2027'; Sdk = $Dotnet10; Api = $Revit2027; Framework = 'net10.0-windows'; Setup = 'RevitMCP-Setup.exe' }
    @{ Year = '2025'; Sdk = $Dotnet8; Api = $Revit2025; Framework = 'net8.0-windows'; Setup = 'RevitMCP-2025-Setup.exe' }
)
foreach ($target in $targets) {
    $target.Sdk = (Get-Command -Name $target.Sdk -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $target.Api = (Resolve-Path -LiteralPath $target.Api).ProviderPath
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$nonce = [Guid]::NewGuid().ToString('N')
$stage = (New-Item -ItemType Directory -Path "$dist\.stage-$nonce").FullName
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$name = "rmcp-$nonce"
$work = (New-Item -ItemType Directory -Path (Join-Path $temp $name)).FullName
try {
    # Include only product source files, license, docs and sample plans.
    $archive = "$stage\RevitMCP-Native-Source.zip"
    $sources = @(
        Get-Item -LiteralPath "$repo\LICENSE.md"
        Get-Item -Path "$PSScriptRoot\Directory.Build.props", "$PSScriptRoot\package.ps1", "$PSScriptRoot\prepare-release.ps1",
            "$PSScriptRoot\README.md", "$PSScriptRoot\Plans.md", "$PSScriptRoot\RELEASE.md",
            "$PSScriptRoot\THIRD-PARTY-NOTICES.txt", "$PSScriptRoot\Examples\curved-bench.cs.txt"
        foreach ($part in 'Addin','Bridge','Installer','Shared') {
            Get-Item -Path "$PSScriptRoot\$part\*.cs"
        }
        foreach ($proj in 'Addin\RevitMCP.Addin.csproj','Bridge\RevitMCP.Bridge.csproj','Installer\RevitMCP.Setup.csproj') {
            Get-Item -LiteralPath "$PSScriptRoot\$proj"
        }
        foreach ($plan in 'Alder-Bend','Cedar-Walk','Juniper','studio') {
            Get-Item -LiteralPath "$PSScriptRoot\Examples\$plan.json"
        }
    )
    $zip = [IO.Compression.ZipFile]::Open($archive, 'Create')
    try {
        foreach ($file in $sources | Sort-Object FullName) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked source file $file" }
            $relative = $file.FullName.Substring($repo.Length + 1).Replace('\','/')
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $relative)
        }
    } finally { $zip.Dispose() }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $work)
    $native = Join-Path $work 'native'
    # The standalone notes and the source archive must work offline even
    # before a release tag exists. Keep the relative links inside the archive.
    $notes = [IO.File]::ReadAllText("$native\RELEASE.md") -replace '\[([^\]]+)\]\(README\.md#[^)]+\)', '$1'
    $notes = $notes.TrimEnd() + "`r`n`r`n" + 'For the full guide, open `native/README.md` in `RevitMCP-Native-Source.zip`.' + "`r`n"
    [IO.File]::WriteAllText("$stage\RELEASE.md", $notes, [Text.UTF8Encoding]::new($false))
    foreach ($target in $targets) {
        $year = $target.Year
        $sdk = $target.Sdk
        $api = $target.Api
        Write-Output "Building Revit $year from the source archive"
        $packageArgs = @{ Year = $year; Dotnet = $sdk; RevitDir = $api; OutputDirectory = $stage }
        if ($CertificateThumbprint) {
            $packageArgs['CertificateThumbprint'] = $CertificateThumbprint
            $packageArgs['TimestampUrl'] = $TimestampUrl
        }
        & "$native\package.ps1" @packageArgs
    }
    $hashes = Get-ChildItem -LiteralPath $stage -File | Sort-Object Name | ForEach-Object {
        (Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name
    }
    $hashes | Set-Content -Encoding Ascii -LiteralPath "$stage\SHA256SUMS.txt"
    [IO.Directory]::Move($stage, $destination)
    Write-Output "Staged packages at $destination"
}
finally {
    $folder = Get-Item -LiteralPath $work
    if ($folder.Parent.FullName -eq $temp -and $folder.Name -eq $name -and
        !($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force
    }
}
