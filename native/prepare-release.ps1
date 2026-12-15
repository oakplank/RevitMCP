# Stage both installers from one clean native source archive. No install into the
# real profile, signing, repository change, upload or network service.
[CmdletBinding()]
param(
    [string]$Dotnet8 = "$env:ProgramW6432\dotnet\dotnet.exe",
    [string]$Dotnet10 = 'dotnet',
    [string]$Revit2025 = "$env:ProgramW6432\Autodesk\Revit 2025",
    [string]$Revit2027 = "$env:ProgramW6432\Autodesk\Revit 2027",
    [ValidateRange(1,9999)][int]$Candidate = 1
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$props = [xml](Get-Content -LiteralPath "$PSScriptRoot\Directory.Build.props" -Raw)
$version = [version]$props.Project.PropertyGroup.Version
$dist = (New-Item -ItemType Directory -Force -Path "$repo\dist").FullName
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
    # Include no Autodesk binaries, previous builds, user drawings or developer settings.
    $archive = "$stage\RevitMCP-Native-Source.zip"
    $sources = @(
        Get-Item -LiteralPath "$repo\LICENSE.md"
        Get-Item -Path "$PSScriptRoot\Directory.Build.props", "$PSScriptRoot\*.ps1", "$PSScriptRoot\*.cmd",
            "$PSScriptRoot\README.md", "$PSScriptRoot\RELEASE.md", "$PSScriptRoot\THIRD-PARTY-NOTICES.txt"
        foreach ($part in 'Addin','Bridge','Installer','PolicyTests','Shared','Tests') {
            Get-Item -Path "$PSScriptRoot\$part\*.cs", "$PSScriptRoot\$part\*.csproj"
        }
        Get-Item -Path "$PSScriptRoot\Tests\verify_*.py"
        foreach ($plan in 'Alder-Bend','Cedar-Walk','Fixture-Check','Juniper','studio') {
            Get-Item -LiteralPath "$PSScriptRoot\Examples\$plan.json"
        }
        foreach ($study in 'Holdout','Second') {
            Get-Item -Path "$PSScriptRoot\Examples\$study\A-*.png", "$PSScriptRoot\Examples\$study\expected\geometry.json"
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
    Copy-Item -LiteralPath "$native\RELEASE.md" -Destination $stage
    foreach ($target in $targets) {
        $year = $target.Year
        $sdk = $target.Sdk
        $api = $target.Api
        Write-Output "Checking Revit $year from the source archive"
        foreach ($suite in 'Tests', 'PolicyTests') {
            & $sdk build "$native\$suite" -c Release --nologo "-p:RevitYear=$year" -m:1
            if ($LASTEXITCODE) { throw "Failed to build $suite for $year." }
            $program = if ($suite -eq 'Tests') { 'RevitMCP.Tests' } else { 'PolicyTests' }
            & "$native\$suite\bin\Release\$($target.Framework)\$program.exe" $api
            if ($LASTEXITCODE) { throw "Failed $suite for $year." }
        }
        & "$native\package.ps1" -Year $year -Dotnet $sdk -RevitDir $api -OutputDirectory $stage
        & "$native\test-install.ps1" -Year $year -Setup "$stage\$($target.Setup)"
    }
    $hashes = Get-ChildItem -LiteralPath $stage -File | Sort-Object Name | ForEach-Object {
        (Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name
    }
    $hashes | Set-Content -Encoding Ascii -LiteralPath "$stage\SHA256SUMS.txt"
    [IO.Directory]::Move($stage, $destination)
    Write-Output "Ready for manual review at $destination"
}
finally {
    # Keep failed staging files for diagnosis, never remove an existing candidate.
    $folder = Get-Item -LiteralPath $work
    if ($folder.Parent.FullName -eq $temp -and $folder.Name -eq $name -and
        !($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force
    }
}
