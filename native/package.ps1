# Build a single installer. Only the named files below can enter the package.
[CmdletBinding()]
param(
    [ValidateSet('2025', '2027')][string]$Year = '2027',
    [string]$Dotnet,
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist'),
    [string]$RevitDir = "$env:ProgramW6432\Autodesk\Revit $Year",
    [string]$CertificateThumbprint,
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'

function Invoke-CodeSign([string[]]$Paths) {
    if ([string]::IsNullOrWhiteSpace($CertificateThumbprint)) { return }
    $thumbprint = ($CertificateThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
    if (!$thumbprint) { throw 'CertificateThumbprint is not a valid certificate thumbprint.' }
    $cert = $null
    foreach ($store in 'Cert:\CurrentUser\My', 'Cert:\LocalMachine\My') {
        $cert = Get-ChildItem -Path $store -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $thumbprint } | Select-Object -First 1
        if ($cert) { break }
    }
    if (!$cert) {
        throw "Code-signing certificate $CertificateThumbprint was not found in CurrentUser\My or LocalMachine\My."
    }
    foreach ($path in $Paths) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Cannot sign missing file: $path" }
        $signature = Set-AuthenticodeSignature -LiteralPath $path -Certificate $cert `
            -HashAlgorithm SHA256 -TimestampServer $TimestampUrl
        if ($signature.Status -ne 'Valid') {
            throw "Code-signing failed for $path ($($signature.Status): $($signature.StatusMessage))."
        }
    }
}

$repo = Split-Path -Parent $PSScriptRoot
$RevitDir = (Resolve-Path -LiteralPath $RevitDir).ProviderPath
foreach ($dll in 'RevitAPI.dll', 'RevitAPIUI.dll') {
    $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $RevitDir $dll)).Version
    if ($version.Major -ne ([int]$Year - 2000)) {
        throw "Expected Revit $Year references. Found $dll $version in $RevitDir."
    }
}
if (!$Dotnet) { $Dotnet = 'dotnet' }
$Dotnet = (Get-Command -Name $Dotnet -CommandType Application | Select-Object -First 1).Source
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$build = @('--configuration', 'Release', '--nologo', '-p:DebugType=none', "-p:RevitYear=$Year", "-p:RevitDir=$RevitDir")
$installer = if ($Year -eq '2025') { 'RevitMCP-2025-Setup.exe' } else { 'RevitMCP-Setup.exe' }

$scratch = Join-Path $PSScriptRoot 'Installer\obj'
$name = 'package-' + [Guid]::NewGuid().ToString('N')
$work = (New-Item -ItemType Directory -Path (Join-Path $scratch $name)).FullName
Push-Location -LiteralPath $work
try {
    # The selected SDK supplies the two compiler DLLs loaded inside Revit.
    # Pin its major version even when both SDKs share the same dotnet.exe.
    $sdk = if ($Year -eq '2025') { '8.0.100' } else { '10.0.100' }
    @{ sdk = @{ version = $sdk; rollForward = 'latestFeature' } } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $work 'global.json') -Encoding Ascii
    & $Dotnet build "$PSScriptRoot\Bridge\RevitMCP.Bridge.csproj" @build --output "$work\bridge"
    if ($LASTEXITCODE) { throw 'Bridge build failed.' }
    & $Dotnet build "$PSScriptRoot\Addin\RevitMCP.Addin.csproj" @build --output "$work\addin"
    if ($LASTEXITCODE) { throw 'Revit add-in build failed.' }

    Invoke-CodeSign -Paths @(
        "$work\bridge\RevitMCP.exe"
        "$work\bridge\RevitMCP.dll"
        "$work\addin\RevitMCP.Addin.dll"
    )

    $payload = New-Item -ItemType Directory -Path "$work\payload"
    $files = @(
        "$work\bridge\RevitMCP.exe"
        "$work\bridge\RevitMCP.dll"
        "$work\bridge\RevitMCP.deps.json"
        "$work\bridge\RevitMCP.runtimeconfig.json"
        "$work\addin\RevitMCP.Addin.dll"
        "$work\addin\RevitMCP.Addin.deps.json"
        "$work\addin\Microsoft.CodeAnalysis.dll"
        "$work\addin\Microsoft.CodeAnalysis.CSharp.dll"
        "$PSScriptRoot\THIRD-PARTY-NOTICES.txt"
        "$repo\LICENSE.md"
    )
    Copy-Item -LiteralPath $files -Destination $payload.FullName
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($payload.FullName, "$work\RevitMCP.zip")
    $setup = "$PSScriptRoot\Installer\RevitMCP.Setup.csproj"
    & $Dotnet publish $setup @build "-p:PayloadZip=$work\RevitMCP.zip" --output "$work\setup"
    if ($LASTEXITCODE) { throw 'Setup build failed.' }

    $dist = New-Item -ItemType Directory -Path $OutputDirectory -Force
    $result = Copy-Item -LiteralPath "$work\setup\$installer" -Destination $dist.FullName -Force -PassThru
    Invoke-CodeSign -Paths @($result.FullName)
    Write-Output "Created $($result.FullName) ($($result.Length) bytes)"
}
finally {
    Pop-Location
    $folder = Get-Item -LiteralPath $work
    if ($folder.Parent.FullName -eq $scratch -and $folder.Name -eq $name -and
        !($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force
    }
}
