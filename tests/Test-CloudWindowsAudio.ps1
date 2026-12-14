# Run in Windows PowerShell 5.1 on a clean GitHub-hosted windows-2025 runner.
param([string]$ReaderPath)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or !$env:RUNNER_TEMP -or ![Environment]::Is64BitProcess -or
    $PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'This dependency bootstrap runs only in 64-bit Windows PowerShell on a GitHub-hosted Windows runner.'
}
if ($ReaderPath) { $ReaderPath = (Resolve-Path -LiteralPath $ReaderPath).ProviderPath }

function Download-CheckedFile([string]$Url, [string]$File, [string]$Sha256) {
    & curl.exe --fail --location --silent --show-error --connect-timeout 15 --max-time 180 --retry 2 --output $File $Url
    if ($LASTEXITCODE -ne 0) { throw "Could not download $Url" }
    if ((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -ne $Sha256) { throw "Digest mismatch for $Url" }
}

Add-Type -AssemblyName System.Speech
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    $synth.SelectVoice('Microsoft David Desktop')
} catch {
    throw 'This runner lacks the Microsoft David Desktop voice required for the independent word timing fixture.'
} finally { $synth.Dispose() }

$follow = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexReplyReader/follow-along'
if (Test-Path -LiteralPath $follow) { throw 'The hosted runner already has a speech runtime; expected a clean test folder.' }
$scratch = Join-Path $env:RUNNER_TEMP ('rr-cloud-audio-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($scratch) | Out-Null
$originalPath = $env:Path
try {
    $wheel = Join-Path $scratch 'vosk.zip'
    $model = Join-Path $scratch 'model.zip'
    $ffmpeg = Join-Path $scratch 'ffmpeg.zip'
    Download-CheckedFile 'https://files.pythonhosted.org/packages/c0/4c/deb0861f7da9696f8a255f1731bb73e9412cca29c4b3888a3fcb2a930a59/vosk-0.3.45-py3-none-win_amd64.whl' $wheel '6994DDC68556C7E5730C3B6F6BAD13320E3519B13CE3ED2AA25A86724E7C10AC'
    Download-CheckedFile 'https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip' $model '30F26242C4EB449F948E42CB302DD7A686CB29A3423A8367F99FF41780942498'
    Download-CheckedFile 'https://github.com/GyanD/codexffmpeg/releases/download/8.0.1/ffmpeg-8.0.1-essentials_build.zip' $ffmpeg 'E2AAEAA0FDBC397D4794828086424D4AAA2102CEF1FB6874F6FFD29C0B88B673'

    Expand-Archive -LiteralPath $model -DestinationPath $follow
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($wheel)
    try {
        foreach ($dll in 'libvosk.dll', 'libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll') {
            $entry = $archive.GetEntry('vosk/' + $dll)
            if (!$entry) { throw "Vosk wheel missing $dll" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $follow $dll))
        }
    } finally { $archive.Dispose() }

    $archive = [IO.Compression.ZipFile]::OpenRead($ffmpeg)
    try {
        $entry = @($archive.Entries | Where-Object FullName -like '*/bin/ffmpeg.exe')
        if ($entry.Count -ne 1) { throw 'Expected one FFmpeg executable in the pinned archive.' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry[0], (Join-Path $scratch 'ffmpeg.exe'))
    } finally { $archive.Dispose() }
    $env:Path = $scratch + ';' + $originalPath
    & (Join-Path $PSScriptRoot 'Test-ChromeAudioFollow.ps1') -ReaderPath $ReaderPath -VerifyPcm
    & (Join-Path $PSScriptRoot 'Test-ChromeAudioFollow.ps1') -ReaderPath $ReaderPath -VerifyPcm -Desktop
    & (Join-Path $PSScriptRoot 'Test-ChromeAudioFollow.ps1') -ReaderPath $ReaderPath -VerifyPcm -Desktop -Prealign
} finally {
    $env:Path = $originalPath
    # The hosted VM owns both dependency folders and is discarded after the job.
}
