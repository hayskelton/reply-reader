# Run with no arguments to stage a build, or supply -ReaderPath to check an existing binary.
# Requires Windows, English Windows OCR, and the .NET Framework compiler. Uses offscreen synthetic text.
param([string]$ReaderPath, [switch]$HostedDesktop)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$work = Join-Path ([IO.Path]::GetTempPath()) ('reply-reader-screenshot-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

try {
    if ($ReaderPath) {
        $ReaderPath = (Resolve-Path -LiteralPath $ReaderPath).ProviderPath
    } else {
        $ReaderPath = Join-Path $work 'reader.exe'
        & (Join-Path $root 'Build.ps1') -OutputPath $ReaderPath | Out-Null
    }
    $check = Join-Path $work 'check.exe'
    & $compiler /nologo /target:exe /warnaserror+ /reference:System.Drawing.dll /reference:System.Windows.Forms.dll "/out:$check" `
        (Join-Path $PSScriptRoot 'ScreenshotFollowCheck.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Could not compile the screenshot follow test.' }
    if ($HostedDesktop) { & $check $ReaderPath --hosted } else { & $check $ReaderPath }
    if ($LASTEXITCODE -ne 0) { throw 'Screenshot follow regression failed.' }
} finally {
    foreach ($name in 'check.exe', 'reader.exe') {
        $file = Join-Path $work $name
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    Remove-Item -LiteralPath $work
}

