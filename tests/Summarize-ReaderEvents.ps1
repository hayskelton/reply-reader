# Summarizes the reader's structured event log (events-YYYY-MM.jsonl): how reads ended, how fast
# they started, which controls were used, and what the tile showed. Reads only; changes nothing.
param(
    [string]$Folder = (Join-Path $env:LOCALAPPDATA 'CodexReplyReader'),
    [datetime]$Since = [datetime]::MinValue,
    [string]$Build
)

$ErrorActionPreference = 'Stop'

function Get-Median([double[]]$values) {
    if (-not $values -or $values.Count -eq 0) { return $null }
    $sorted = $values | Sort-Object
    $middle = [int][math]::Floor(($sorted.Count - 1) / 2)
    if ($sorted.Count % 2) { return $sorted[$middle] }
    return ($sorted[$middle] + $sorted[$middle + 1]) / 2
}

function Write-Tally($title, $rows, [scriptblock]$key) {
    "`n$title"
    $groups = @($rows | Group-Object $key | Sort-Object Count -Descending)
    if ($groups.Count -eq 0) { '  none'; return }
    foreach ($group in $groups) { '  {0,4}  {1}' -f $group.Count, $group.Name }
}

$files = @(Get-ChildItem -LiteralPath $Folder -Filter 'events-*.jsonl' -ErrorAction SilentlyContinue | Sort-Object Name)
if ($files.Count -eq 0) { "No event log in $Folder yet."; return }

$events = foreach ($file in $files) {
    foreach ($line in [IO.File]::ReadLines($file.FullName)) {
        if ($line.Trim()) { try { $line | ConvertFrom-Json } catch { } }
    }
}
$events = @($events | Where-Object { [datetimeoffset]::Parse($_.ts).LocalDateTime -ge $Since -and (-not $Build -or $_.build -eq $Build) })
if ($events.Count -eq 0) { 'No events match.'; return }

"Events: $($events.Count) from $($events[0].ts.Substring(0, 16)) to $($events[-1].ts.Substring(0, 16))"
"Builds: " + ((@($events | Group-Object build) | ForEach-Object { "$($_.Name) ($($_.Count))" }) -join ', ')
"Sessions: " + @($events | Group-Object session).Count

$reads = @($events | Where-Object event -eq 'read_summary')
"`nReads: $($reads.Count)"
if ($reads.Count -gt 0) {
    $played = @($reads | Where-Object { $_.first_audio_ms })
    $finished = @($reads | Where-Object outcome -eq 'Completed')
    $stopped = @($reads | Where-Object reason -eq 'UserStopped')
    $failed = @($reads | Where-Object { $_.outcome -in 'Failed', 'TimedOut' })
    '  reached audio {0} ({1:P0}), played to the end {2}, stopped by listener {3}, failed or timed out {4}' -f `
        $played.Count, ($played.Count / $reads.Count), $finished.Count, $stopped.Count, $failed.Count
    '  median ms to reply found {0}, to first audio {1}' -f (Get-Median @($reads.found_ms | Where-Object { $_ })),
        (Get-Median @($played.first_audio_ms))
    '  median share heard when stopped early {0}' -f (Get-Median @($stopped.heard_share | Where-Object { $null -ne $_ }))
    Write-Tally 'Read outcome by stage and reason' $reads { "$($_.outcome) / $($_.stage) / $($_.reason)" }
    Write-Tally 'Read trigger' $reads { "$($_.trigger)" }
    Write-Tally 'App and reply source' $reads { "$($_.app) / $($_.source)" }
    Write-Tally 'Tile said before the press -> outcome' $reads { "$($_.target_before) -> $($_.outcome)" }
    Write-Tally 'Follow mode, page range found, fell back to tile' $reads {
        "$($_.follow_mode) / page_range=$($_.page_range) / fallbacks=$([int]$_.n_page_fallbacks) / issues=$([int]$_.n_follow_issues)" }
}

# On-page highlighting: what the reader believes it drew, then what screenshots showed.
$onPage = @($reads | Where-Object { $_.follow_mode -eq 'Page' -and $_.first_audio_ms })
"`nOn-page highlighting: $($onPage.Count) reads that reached audio in On page mode"
if ($onPage.Count -gt 0) {
    $seconds = { param($name) [math]::Round((@($onPage | ForEach-Object { [double]$_.$name }) | Measure-Object -Sum).Sum, 0) }
    '  seconds with the word highlighted {0}, sentence only {1}, nothing {2}, no page range {3}, chat not in front {4}' -f `
        (& $seconds 'hl_word_s'), (& $seconds 'hl_sentence_only_s'), (& $seconds 'hl_nothing_s'),
        (& $seconds 'hl_no_page_range_s'), (& $seconds 'hl_chat_not_in_front_s')
    '  median share of in-front playback with the word highlighted {0}' -f (Get-Median @($onPage.hl_word_share | Where-Object { $null -ne $_ }))
    '  reads with no page range at all {0}' -f @($onPage | Where-Object { -not $_.page_range }).Count
}
$samples = @($events | Where-Object event -eq 'highlight_sample')
Write-Tally 'Screenshot verdicts (surface / result)' $samples { "$($_.surface) / $($_.result)" }
Write-Tally 'Screenshot sentence check (surface / sentence)' @($samples | Where-Object sentence) { "$($_.surface) / $($_.sentence)" }
Write-Tally 'Why a frame had no word to check' @($samples | Where-Object word_gap) { "$($_.word_gap)" }
$bad = @($samples | Where-Object { $_.result -in 'Missing', 'WrongWord' } | Select-Object -Last 5)
if ($bad.Count -gt 0) { '  latest frames to look at:'; $bad | ForEach-Object { "    $($_.result)  $($_.file)" } }

$controls = @($events | Where-Object event -eq 'control')
Write-Tally 'Controls (control / via)' $controls { "$($_.control) / $($_.via)" }
$resumes = @($controls | Where-Object control -eq 'resume')
if ($resumes.Count -gt 0) { '  median seconds paused before resume {0}' -f (Get-Median @($resumes.paused_for_s)) }

$offers = @($events | Where-Object event -eq 'switch_offer')
Write-Tally 'Read-this-chat offer (action / reason)' $offers { "$($_.action) / $($_.reason)" }
Write-Tally 'Problems shown (channel / code)' @($events | Where-Object event -eq 'problem_shown') { "$($_.channel) / $($_.code)" }
Write-Tally 'Tile actions' @($events | Where-Object event -eq 'tile') { "$($_.action)" }
Write-Tally 'Idle tile states' @($events | Where-Object { $_.event -eq 'target' -and -not $_.reading }) { "$($_.state) $($_.note)" }
Write-Tally 'Readiness shown (highlight / voice)' @($events | Where-Object event -eq 'readiness') { "$($_.highlight) / $($_.voice)" }
Write-Tally 'Follow-along issues' @($events | Where-Object event -eq 'follow_along_issue') { ($_.detail -replace '^.*?\| ?', '') }
