param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [Parameter(Mandatory = $true)][string]$IntermediateDirectory,
    [Parameter(Mandatory = $true)][string]$NoticesFile
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$apktoolUrl = 'https://github.com/iBotPeaches/Apktool/releases/download/v3.0.3/apktool_3.0.3.jar'
$apktoolSha256 = 'dbf930b076c6b9be08d57c449cacefc3bdd6b71ebd59b3066fc0e1f5b14f9423'
$signerUrl = 'https://github.com/patrickfav/uber-apk-signer/releases/download/v1.3.0/uber-apk-signer-1.3.0.jar'
$signerSha256 = 'e1299fd6fcf4da527dd53735b56127e8ea922a321128123b9c32d619bba1d835'
$javaUrl = 'https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.12%2B8/OpenJDK21U-jdk_x64_windows_hotspot_21.0.12_8.zip'
$javaSha256 = '9ba963ee2371874a74185d18bc7bb2ab9407df7683300855ed7606e0662321d0'
$loaderUrl = 'https://raw.githubusercontent.com/veygax/eventhorizon/9ffe7009ae10601bf72ed57455d31ef051495f84/app/src/main/assets/ovrplatform/libovrplatformloader.so'
$loaderSha256 = '1f6d43e6b7b82960efdaf6596953272c32022316375ddca1eddc56e15b026ca2'
$bundleVersion = 'Apktool 3.0.3; Uber APK Signer 1.3.0; Eclipse Temurin JDK 21.0.12+8 Windows x64; Event Horizon loader 9ffe7009ae10601bf72ed57455d31ef051495f84'

function Get-Sha256([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
}

function Get-VerifiedDownload([string]$Url, [string]$FileName, [string]$ExpectedHash) {
    $path = Join-Path $IntermediateDirectory $FileName
    if ((Test-Path -LiteralPath $path) -and (Get-Sha256 $path) -eq $ExpectedHash) { return $path }
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    $partial = $path + '.download'
    try {
        $client = New-Object Net.WebClient
        try { $client.DownloadFile($Url, $partial) } finally { $client.Dispose() }
        if ((Get-Sha256 $partial) -ne $ExpectedHash) { throw "Pinned SHA-256 verification failed for $FileName." }
        Move-Item -LiteralPath $partial -Destination $path -Force
        return $path
    }
    finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
    }
}

function Test-ExistingBundle([string]$Directory) {
    $versionPath = Join-Path $Directory 'tool-bundle.txt'
    $manifestPath = Join-Path $Directory 'bundle-manifest.sha256'
    if (!(Test-Path -LiteralPath $versionPath) -or !(Test-Path -LiteralPath $manifestPath)) { return $false }
    if ((Get-Content -LiteralPath $versionPath -Raw).Trim() -ne $bundleVersion) { return $false }
    foreach ($line in Get-Content -LiteralPath $manifestPath) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $fields = $line -split "`t", 2
        if ($fields.Count -ne 2) { return $false }
        $file = Join-Path $Directory ($fields[1].Replace('/', [IO.Path]::DirectorySeparatorChar))
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Sha256 $file) -ne $fields[0]) { return $false }
    }
    $apktool = Join-Path $Directory 'apktool_3.0.3.jar'
    $signer = Join-Path $Directory 'uber-apk-signer-1.3.0.jar'
    $loader = Join-Path $Directory 'libovrplatformloader.so'
    if ((Get-Sha256 $apktool) -ne $apktoolSha256 -or (Get-Sha256 $signer) -ne $signerSha256 -or (Get-Sha256 $loader) -ne $loaderSha256) { return $false }
    return $true
}

$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$IntermediateDirectory = [IO.Path]::GetFullPath($IntermediateDirectory)
New-Item -ItemType Directory -Force -Path $OutputDirectory, $IntermediateDirectory | Out-Null
if (Test-ExistingBundle $OutputDirectory) { Write-Host 'Pinned Quest APK Renamer tools are already bundled and verified.'; exit 0 }

$stage = Join-Path $IntermediateDirectory ('bundle-stage-' + [Guid]::NewGuid().ToString('N'))
$extract = Join-Path $IntermediateDirectory ('jdk-extract-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $stage, $extract | Out-Null
try {
    $apktool = Get-VerifiedDownload $apktoolUrl 'apktool_3.0.3.jar' $apktoolSha256
    $signer = Get-VerifiedDownload $signerUrl 'uber-apk-signer-1.3.0.jar' $signerSha256
    $javaArchive = Get-VerifiedDownload $javaUrl 'OpenJDK21U-jdk_x64_windows_hotspot_21.0.12_8.zip' $javaSha256
    $loader = Get-VerifiedDownload $loaderUrl 'libovrplatformloader.so' $loaderSha256

    Copy-Item -LiteralPath $apktool -Destination (Join-Path $stage 'apktool_3.0.3.jar')
    Copy-Item -LiteralPath $signer -Destination (Join-Path $stage 'uber-apk-signer-1.3.0.jar')
    Copy-Item -LiteralPath $loader -Destination (Join-Path $stage 'libovrplatformloader.so')
    Copy-Item -LiteralPath $NoticesFile -Destination (Join-Path $stage 'THIRD-PARTY-NOTICES.txt')
    Set-Content -LiteralPath (Join-Path $stage 'tool-bundle.txt') -Value $bundleVersion -Encoding UTF8

    $zip = [IO.Compression.ZipFile]::OpenRead($javaArchive)
    try {
        $extractRoot = [IO.Path]::GetFullPath($extract) + [IO.Path]::DirectorySeparatorChar
        foreach ($entry in $zip.Entries) {
            $destination = [IO.Path]::GetFullPath([IO.Path]::Combine($extract, $entry.FullName.Replace('/', [IO.Path]::DirectorySeparatorChar)))
            if (!$destination.StartsWith($extractRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'The verified Temurin archive contains an unsafe path.' }
            if ($entry.FullName.EndsWith('/')) { New-Item -ItemType Directory -Force -Path $destination | Out-Null; continue }
            New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($destination)) | Out-Null
            $inputStream = $entry.Open()
            try { $outputStream = [IO.File]::Create($destination); try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() } }
            finally { $inputStream.Dispose() }
        }
    }
    finally { $zip.Dispose() }
    $jlink = Get-ChildItem -LiteralPath $extract -Filter jlink.exe -Recurse | Select-Object -First 1
    if ($null -eq $jlink) { throw 'The verified Temurin archive did not contain jlink.exe.' }
    $javaOutput = Join-Path $stage 'java'
    & $jlink.FullName '--add-modules' 'ALL-MODULE-PATH' '--strip-debug' '--no-header-files' '--no-man-pages' '--compress=2' '--output' $javaOutput
    if ($LASTEXITCODE -ne 0) { throw "Temurin jlink failed with exit code $LASTEXITCODE." }
    $javaExe = Join-Path $javaOutput 'bin\java.exe'
    $keytoolExe = Join-Path $javaOutput 'bin\keytool.exe'
    if (!(Test-Path -LiteralPath $javaExe) -or !(Test-Path -LiteralPath $keytoolExe)) { throw 'The bundled Java runtime is missing java.exe or keytool.exe.' }
    & $javaExe '-version'
    if ($LASTEXITCODE -ne 0) { throw 'The generated Java runtime did not start successfully.' }

    $licenseRoot = Join-Path $stage 'licenses'
    New-Item -ItemType Directory -Force -Path $licenseRoot | Out-Null
    foreach ($artifact in @(@{ Path = (Join-Path $stage 'apktool_3.0.3.jar'); Name = 'Apktool' }, @{ Path = (Join-Path $stage 'uber-apk-signer-1.3.0.jar'); Name = 'Uber-APK-Signer' })) {
        $archive = [IO.Compression.ZipFile]::OpenRead($artifact.Path)
        try {
            $legalEntries = @($archive.Entries | Where-Object { $_.FullName -match '(^|/)META-INF/(LICENSE|NOTICE)(\.[^/]*)?$' })
            if ($legalEntries.Count -eq 0) { throw "The $($artifact.Name) JAR does not include its license or notice files." }
            $target = Join-Path $licenseRoot $artifact.Name
            New-Item -ItemType Directory -Force -Path $target | Out-Null
            foreach ($entry in $legalEntries) {
                $name = [IO.Path]::GetFileName($entry.FullName)
                if (!$name) { continue }
                $output = Join-Path $target $name
                $inputStream = $entry.Open()
                try { $fileStream = [IO.File]::Create($output); try { $inputStream.CopyTo($fileStream) } finally { $fileStream.Dispose() } }
                finally { $inputStream.Dispose() }
            }
        }
        finally { $archive.Dispose() }
    }
    if (!(Get-ChildItem -LiteralPath (Join-Path $javaOutput 'legal') -Recurse -ErrorAction SilentlyContinue | Where-Object { !$_.PSIsContainer } | Select-Object -First 1)) { throw 'The generated Temurin runtime does not include its legal notices.' }

    $manifest = Join-Path $stage 'bundle-manifest.sha256'
    $entries = Get-ChildItem -LiteralPath $stage -Recurse | Where-Object { !$_.PSIsContainer -and $_.FullName -ne $manifest } | Sort-Object FullName
    $lines = foreach ($entry in $entries) {
        $relative = $entry.FullName.Substring($stage.Length).TrimStart('\', '/') -replace '\\', '/'
        (Get-Sha256 $entry.FullName) + "`t" + $relative
    }
    Set-Content -LiteralPath $manifest -Value $lines -Encoding ASCII

    if (!(Test-ExistingBundle $stage)) { throw 'The staged Quest APK Renamer tool bundle did not pass its integrity check.' }
    $previous = $OutputDirectory + '.previous-' + [Guid]::NewGuid().ToString('N')
    if (Test-Path -LiteralPath $OutputDirectory) { Move-Item -LiteralPath $OutputDirectory -Destination $previous }
    try { Move-Item -LiteralPath $stage -Destination $OutputDirectory }
    catch {
        if ((Test-Path -LiteralPath $previous) -and !(Test-Path -LiteralPath $OutputDirectory)) { Move-Item -LiteralPath $previous -Destination $OutputDirectory }
        throw
    }
    if (Test-Path -LiteralPath $previous) { Remove-Item -LiteralPath $previous -Recurse -Force }
    Write-Host 'Bundled and verified Apktool 3.0.3, Uber APK Signer 1.3.0, Temurin JDK 21.0.12+8 runtime, and the optional firmware patch.'
}
finally {
    if (Test-Path -LiteralPath $extract) { Remove-Item -LiteralPath $extract -Recurse -Force }
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
