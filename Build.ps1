param([string]$OutputPath = (Join-Path $PSScriptRoot 'Codex Reply Reader.exe'))

$ErrorActionPreference = 'Stop'

$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$speechRoot = Join-Path $env:WINDIR 'Microsoft.NET/assembly/GAC_MSIL/System.Speech'
$speech = @(Get-ChildItem -LiteralPath $speechRoot -Filter System.Speech.dll -Recurse)
if ($speech.Count -ne 1) { throw 'Could not identify the Windows System.Speech assembly.' }
$kitsRoot = (Get-ItemProperty -LiteralPath 'HKLM:/SOFTWARE/Microsoft/Windows Kits/Installed Roots').KitsRoot10
$winmd = Get-ChildItem -Path (Join-Path $kitsRoot 'UnionMetadata/10.*/Windows.winmd') |
    Sort-Object { [version]$_.Directory.Name } -Descending | Select-Object -First 1
if (-not $winmd) { throw 'The Windows 10 or later SDK metadata is required to build local word recognition.' }

$source = Join-Path $PSScriptRoot 'ReplyReader.cs'
$activeReplySource = Join-Path $PSScriptRoot 'ActiveReply.cs'
$claudeReplySource = Join-Path $PSScriptRoot 'ClaudeCodeReply.cs'
$openAiSource = Join-Path $PSScriptRoot 'OpenAiSpeech.cs'
$localSource = Join-Path $PSScriptRoot 'LocalVoice.cs'
$agentSource = Join-Path $PSScriptRoot 'AgentVoices.cs'
$localWorker = Join-Path $PSScriptRoot 'LocalVoice.py'
$panelSource = Join-Path $PSScriptRoot 'ReaderPanel.cs'
$tileSource = Join-Path $PSScriptRoot 'ReaderTile.cs'
$playbackSource = Join-Path $PSScriptRoot 'PlaybackAudio.cs'
$desktopTransportSource = Join-Path $PSScriptRoot 'DesktopTransport.cs'
$waveOutputSource = Join-Path $PSScriptRoot 'WaveOutput.cs'
$sectionsSource = @('ReadingSections.cs','NarrationText.cs','NarrationLinks.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$followAlongSource = Join-Path $PSScriptRoot 'FollowAlong.cs'
$pageHighlightSource = @('PageHighlight.cs', 'ParagraphPlay.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$pageSamplesSource = Join-Path $PSScriptRoot 'PageSamples.cs'
$pageSampleCheckSource = Join-Path $PSScriptRoot 'PageSampleCheck.cs'
$readRunSource = Join-Path $PSScriptRoot 'ReadRun.cs'
$diagnosticsCheckSource = Join-Path $PSScriptRoot 'DiagnosticsCheck.cs'
$pageHighlightCheckSource = Join-Path $PSScriptRoot 'PageHighlightCheck.cs'
$eventLogSource = Join-Path $PSScriptRoot 'EventLog.cs'
$speechTranscriptSource = Join-Path $PSScriptRoot 'SpeechTranscriptReview.cs'
$screenshotSources = @('WindowsWordOcr.cs', 'ScreenshotViewport.cs', 'ScreenshotWordMap.cs',
    'ScreenshotWordMapCheck.cs', 'ScreenshotFollowAlong.cs', 'ReplyPixels.cs', 'HighlightReplay.cs', 'ReplayReview.cs', 'ReplayWindow.cs',
    'TrackingChecks.cs', 'PageTracking.cs', 'ReplyTracker.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$chromeSources = @('ChromeNativeBridge.cs', 'ChromeReading.cs', 'ChromeWordMap.cs',
    'ChromeWordMapCheck.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
$icon = Join-Path $PSScriptRoot 'Reader.ico'
$output = $OutputPath
& (Join-Path $framework 'csc.exe') /nologo /target:winexe /optimize+ /warnaserror+ `
    "/out:$output" "/win32icon:$icon" "/resource:$icon,ReplyReader.Icon" "/reference:$($speech[0].FullName)" `
    $localSource $agentSource "/resource:$localWorker,ReplyReader.LocalVoice" "/reference:$framework/WPF/UIAutomationClient.dll" `
    "/reference:$framework/WPF/UIAutomationTypes.dll" `
    "/reference:$($winmd.FullName)" "/reference:$framework/System.Runtime.WindowsRuntime.dll" `
    "/reference:$framework/System.Runtime.dll" @screenshotSources @chromeSources $desktopTransportSource `
    "/reference:$framework/WPF/WindowsBase.dll" /reference:System.Security.dll /reference:System.Web.Extensions.dll /reference:System.Net.Http.dll $source $activeReplySource $claudeReplySource $openAiSource $panelSource $tileSource $playbackSource $waveOutputSource $sectionsSource $followAlongSource $pageHighlightSource $pageSamplesSource $pageSampleCheckSource $readRunSource $diagnosticsCheckSource $pageHighlightCheckSource $eventLogSource $speechTranscriptSource
if ($LASTEXITCODE -ne 0) { throw 'Codex Reply Reader compilation failed.' }
Get-Item -LiteralPath $output
