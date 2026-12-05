param([string]$ReaderPath)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$work = Join-Path ([IO.Path]::GetTempPath()) ('reply-reader-claude-lookup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

try {
    if ($ReaderPath) {
        $ReaderPath = (Resolve-Path -LiteralPath $ReaderPath).ProviderPath
    } else {
        $ReaderPath = Join-Path $work 'reader.exe'
        & (Join-Path $root 'Build.ps1') -OutputPath $ReaderPath | Out-Null
    }

    $check = Join-Path $work 'check.exe'
    & (Join-Path $framework 'csc.exe') /nologo /target:exe /warnaserror+ "/out:$check" `
        "/reference:$framework/WPF/WindowsBase.dll" `
        "/reference:$framework/WPF/UIAutomationClient.dll" `
        "/reference:$framework/WPF/UIAutomationTypes.dll" `
        "/reference:$framework/WPF/UIAutomationProvider.dll" `
        (Join-Path $PSScriptRoot 'ClaudeLookupFixture.cs') (Join-Path $PSScriptRoot 'ClaudeLookupCheck.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Could not compile the Claude lookup fixture.' }

    $stdout = Join-Path $work 'check-output.txt'
    $stderr = Join-Path $work 'check-error.txt'
    $process = Start-Process -FilePath $check -ArgumentList ('"' + $ReaderPath + '"') -WindowStyle Hidden `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    $null = $process.Handle
    if (!$process.WaitForExit(30000)) {
        Stop-Process -InputObject $process
        throw 'The Claude lookup fixture timed out.'
    }
    Get-Content -LiteralPath $stdout
    Get-Content -LiteralPath $stderr
    $result = $process.ExitCode
    if ($null -eq $result) { throw 'The Claude lookup fixture did not return an exit code.' }
} finally {
    # Remove only the files created by this invocation.
    foreach ($name in 'reader.exe', 'check.exe', 'check-output.txt', 'check-error.txt') {
        $file = Join-Path $work $name
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    Remove-Item -LiteralPath $work
}

exit $result
