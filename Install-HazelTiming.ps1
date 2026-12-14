param([switch]$Disable)

$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'CodexReplyReader/voices'
$runtime = Join-Path $root 'hazel-timing-v1'
$flag = Join-Path $runtime 'ready.txt'
$python = Join-Path $runtime 'Scripts/python.exe'
$original = Join-Path $root 'runtime/Scripts/python.exe'

foreach ($item in $root, $runtime, $flag) {
    if ((Test-Path -LiteralPath $item) -and
        ((Get-Item -Force -LiteralPath $item).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Expected a local Reply Reader folder or file.'
    }
}
if ($Disable) {
    if (Test-Path -LiteralPath $flag) { Set-Content -LiteralPath $flag -Encoding ascii -Value 0 }
    Write-Output 'The next Hazel worker will use the standard local recognizer.'
    return
}

$model = Join-Path $root 'vits-piper-en_US-hfc_female-medium/en_US-hfc_female-medium.onnx'
if (!(Test-Path -LiteralPath $original) -or !(Test-Path -LiteralPath $model) -or
    !(Test-Path -LiteralPath "$model.json")) { throw 'Install the local Hazel voice first.' }
if (!(Test-Path -LiteralPath $runtime)) {
    & $original -I -m venv $runtime
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the isolated Hazel timing environment.' }
}
if (!(Test-Path -LiteralPath (Join-Path $runtime 'pyvenv.cfg')) -or !(Test-Path -LiteralPath $python)) {
    throw 'Incomplete Hazel timing environment. The original voice remains available.'
}
$packages = @(
    'piper-tts==1.9.1', 'onnx==1.23.2', 'onnxruntime==1.32.0', 'numpy==2.5.5',
    'protobuf==7.37.0', 'typing_extensions==4.16.0', 'ml_dtypes==0.7.0',
    'flatbuffers==26.12.11', 'packaging==26.4', 'pathvalidate==3.3.1'
)
& $python -I -m pip --disable-pip-version-check install --only-binary=:all: @packages
if ($LASTEXITCODE -ne 0) { throw 'Hazel timing dependencies failed to install.' }

$probe = @"
import os, runpy, sys
worker = runpy.run_path(sys.argv[1])
os.chdir(sys.argv[2])
voice = worker['load_timed']()
for text, expected in [('I can see it in the toolbar.', 7), ('A gentle breeze moved through the orchard.', 7)]:
    pcm, marks = worker['timed_audio'](voice, text)
    if not (len(marks) == expected and all(0 <= a < b <= len(pcm) // 2 for _, _, a, b in marks)):
        raise RuntimeError('Invalid sample positions')
"@
$probe | & $python -I -B -X utf8 - (Join-Path $PSScriptRoot 'LocalVoice.py') $root
if ($LASTEXITCODE -ne 0) { throw 'Hazel timing smoke test failed.' }
Set-Content -LiteralPath $flag -Encoding ascii -Value 1
Write-Output 'Hazel model timings verified for the next local worker.'
