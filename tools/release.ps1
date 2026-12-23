<#
.SYNOPSIS
  Builds a MIRA release: the PC zip, the signed APK, and MIRA-update.json, which the in-app updaters read.

.DESCRIPTION
  The version comes from Directory.Build.props. Nothing is uploaded; the command to publish is printed at the end.
  MIRA-update.json is signed with the release key, the same one that signs the APK. The apps refuse anything else.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\release.ps1 -Notes "Faster gallery."
#>
param(
    [string]$Notes = '',
    [string]$NotesFile,
    [ValidateSet('All', 'Windows', 'Android', 'Sign')][string]$Step = 'All',
    [string]$Version,      # testing only: overrides Directory.Build.props
    [string]$UpdateFeed,   # testing only: where the built APK looks for updates
    [string]$Keystore = "$HOME\.mira\mira-release.keystore"
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (-not $Version) { $Version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version }
if ($Version -notmatch '^\d+\.\d{1,2}\.\d{1,2}$') { throw "Version must look like 1.2.3 (found '$Version')." }
if ($NotesFile) { $Notes = [IO.File]::ReadAllText((Resolve-Path $NotesFile)) }

$out = "$root\artifacts\release-$Version"
$zipName = "MIRA-$Version-win-x64.zip"
$apkName = "MIRA-$Version-android.apk"
New-Item -ItemType Directory -Force $out | Out-Null
$password = (Get-Content "$Keystore.pass" -TotalCount 1).Trim()

function Build-Windows {
    $publish = "$out\build-windows"
    if (Test-Path $publish) { throw "$publish already exists. Delete it first." }
    dotnet publish "$root\src\Mira.Desktop" -p:PublishProfile=Portable-win-x64 "-p:PublishDir=$publish\" "-p:Version=$Version" | Select-Object -Last 3
    if ($LASTEXITCODE) { throw 'The PC build failed.' }
    foreach ($private in 'Data', 'mira.json') { if (Test-Path "$publish\$private") { throw "$private must never be in a release." } }

    # Entries are added one by one: .NET Framework's CreateFromDirectory writes backslashes, which some unzip tools mishandle.
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open("$out\$zipName", 'Create')
    try {
        foreach ($file in Get-ChildItem $publish -Recurse -File) {
            $name = $file.FullName.Substring($publish.Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $name, 'Optimal')
        }
    }
    finally { $zip.Dispose() }
}

function Build-Android {
    $sdk = "${env:ProgramFiles(x86)}\Android\android-sdk"
    $jdk = Get-ChildItem "$env:ProgramFiles\Android\openjdk" -Directory | Sort-Object Name | Select-Object -Last 1 -ExpandProperty FullName
    $env:MIRA_KEYSTORE_PASS = $password
    try {
        $arguments = @("$root\src\Mira.Mobile", '-c', 'Release', '-f', 'net11.0-android', "-p:Version=$Version", "-p:MiraKeystore=$Keystore",
            "-p:JavaSdkDirectory=$jdk", "-p:AndroidSdkDirectory=$sdk", '-o', "$out\build-android")
        if ($UpdateFeed) { $arguments += "-p:MiraUpdateFeed=$UpdateFeed" }
        dotnet publish @arguments | Select-Object -Last 3
        if ($LASTEXITCODE) { throw 'The Android build failed.' }
    }
    finally { $env:MIRA_KEYSTORE_PASS = $null }

    Copy-Item "$out\build-android\app.mira.mobile-Signed.apk" "$out\$apkName"
    $tools = Get-ChildItem "$sdk\build-tools" -Directory | Sort-Object { [version]($_.Name -replace '-.*') } | Select-Object -Last 1 -ExpandProperty FullName
    & "$jdk\bin\java.exe" -jar "$tools\lib\apksigner.jar" verify "$out\$apkName"
    if ($LASTEXITCODE) { throw 'The APK signature is not valid.' }
}

function Get-Package([string]$name) {
    $file = Get-Item "$out\$name"
    [ordered]@{ file = $name; size = $file.Length; sha256 = (Get-FileHash $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
}

function Write-Manifest {
    $payload = [Text.Encoding]::UTF8.GetBytes(([ordered]@{
        version = $Version; notes = $Notes; windows = Get-Package $zipName; android = Get-Package $apkName
    } | ConvertTo-Json))
    $certificate = New-Object Security.Cryptography.X509Certificates.X509Certificate2($Keystore, $password, 'EphemeralKeySet')
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
    $signature = $key.SignData($payload, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $envelope = [ordered]@{ payload = [Convert]::ToBase64String($payload); signature = [Convert]::ToBase64String($signature) } | ConvertTo-Json
    [IO.File]::WriteAllText("$out\MIRA-update.json", $envelope)
}

if ($Step -in 'All', 'Windows') { Build-Windows }
if ($Step -in 'All', 'Android') { Build-Android }
if ($Step -in 'All', 'Sign') {
    Write-Manifest
    Get-ChildItem $out -File | Select-Object Name, Length | Format-Table
    "To publish (the tag must be v$Version, and the release must be a full release, not a pre-release):"
    "  gh release create v$Version `"$out\$zipName`" `"$out\$apkName`" `"$out\MIRA-update.json`" --title `"MIRA $Version`""
}
