param([string]$ReaderPath, [ValidateRange(1, 100)][int]$PollMilliseconds = 15, [switch]$VerifyPcm, [switch]$Desktop,
    [ValidateSet("piper","hazel","willow","ivy")][string]$LocalVoice, [switch]$Prealign)

$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ('reply-reader-chrome-audio-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
try {
    if ($ReaderPath) {
        $ReaderPath = (Resolve-Path -LiteralPath $ReaderPath).ProviderPath
    } else {
        $ReaderPath = Join-Path $work 'reader.exe'
        & (Join-Path (Split-Path -Parent $PSScriptRoot) 'Build.ps1') -OutputPath $ReaderPath | Out-Null
    }
    $framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
    $speech = @(Get-ChildItem -Path "$env:WINDIR/Microsoft.NET/assembly/GAC_MSIL/System.Speech/*/System.Speech.dll")
    if ($speech.Count -ne 1) { throw 'Windows System.Speech is required.' }
    $check = Join-Path $work 'check.exe'
    & (Join-Path $framework 'csc.exe') /nologo /optimize+ /warnaserror+ "/out:$check" "/reference:$($speech[0].FullName)" (Join-Path $PSScriptRoot 'ChromeAudioFollowCheck.cs')
    if ($LASTEXITCODE) { throw 'Could not compile the offline speech timing check.' }
    $flags = @()
    if ($VerifyPcm) { $flags += '--verify-pcm' }
    if ($Desktop) { $flags += '--desktop' }
    if ($LocalVoice) { $flags += $LocalVoice }
    if ($Prealign) { $flags += '--prealign' }
    & $check $ReaderPath $PollMilliseconds @flags
    if ($LASTEXITCODE) { throw 'Offline speech timing check failed.' }
} finally {
    foreach ($name in 'reader.exe', 'check.exe') {
        $file = Join-Path $work $name
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    Remove-Item -LiteralPath $work
}
