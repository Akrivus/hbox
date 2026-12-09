$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path $PSScriptRoot -Parent
$taskRequired = [System.Collections.Generic.List[string]]::new()
foreach ($taskShow in @('polbots', 'pbnn', 'AppyDays', 'RomeBots', 'SpaceDrivel')) {
    foreach ($taskPart in @('Live Reactions/Dialogue Generation', 'Live Reactions/Acknowledgement Retry', 'YouTube Chat/Pitch Candidate', 'YouTube Chat/Pitch Evaluator')) {
        $taskRequired.Add("$taskShow/Prompts/$taskPart.md")
    }
}
foreach ($taskPart in @('Episode Reports/Summary', 'Episode Reports/Chunk', 'Episode Reports/Condense', 'Source Generation/Web', 'Source Generation/YouTube', 'Source Generation/Polymarket')) {
    $taskRequired.Add("WWW/Prompts/$taskPart.md")
}
foreach ($taskPart in @('Recap', 'Recap/Batch Summary', 'Recap/Final Synthesis', 'Recap/Report Context', 'Soccer Mode/Dialogue Generation', 'Soccer Mode/Behavior Generation', 'Soccer Mode/Roster Context', 'Soccer Mode/Scheduled Match',
    'Soccer Mode/Idea Seeds/Pregame', 'Soccer Mode/Idea Seeds/Postgame', 'Soccer Mode/Idea Seeds/Integrity Hearing', 'Soccer Mode/Idea Seeds/Rivalry Fallout')) {
    $taskRequired.Add("polbots/Prompts/$taskPart.md")
}
foreach ($taskSeed in @('Pregame', 'GoalScoredEvent', 'RefereeShortWhistleEvent', 'KeeperSavesTheBallEvent', 'BallHitTheWoodWorkEvent', 'PlayerSlideTackleEvent', 'Other')) {
    $taskRequired.Add("polbots/Prompts/Soccer Mode/Interrupt Seeds/$taskSeed.md")
}
foreach ($taskRole in @('Observer', 'Home', 'Away', 'Host', 'Council', 'Nearby')) {
    $taskRequired.Add("polbots/Prompts/Soccer Mode/Affinities/$taskRole.md")
}
foreach ($taskPart in @('Studio', 'Media')) { $taskRequired.Add("pbnn/Prompts/Fixtures/$taskPart.md") }
foreach ($taskRelative in $taskRequired) {
    $taskPath = Join-Path $taskRoot "Vault/$taskRelative"
    if (!(Test-Path -LiteralPath $taskPath) -or [string]::IsNullOrWhiteSpace([IO.File]::ReadAllText($taskPath))) {
        throw "Required release prompt is missing or blank: Vault/$taskRelative"
    }
}
$taskFiles = Get-ChildItem (Join-Path $taskRoot 'Assets/Core'), (Join-Path $taskRoot 'Assets/Scenes'), (Join-Path $taskRoot 'Assets/Editor') -Filter '*.cs' -Recurse
foreach ($taskFile in $taskFiles) {
    $taskMetaPath = $taskFile.FullName + '.meta'
    if (!(Test-Path -LiteralPath $taskMetaPath)) { throw "Script metadata is missing: $taskMetaPath" }
    $taskGuid = [regex]::Match([IO.File]::ReadAllText($taskMetaPath), '(?m)^guid:\s*(\S+)')
    if (!$taskGuid.Success -or $taskGuid.Groups[1].Value -notmatch '^[0-9a-fA-F]{32}$') {
        throw "Invalid Unity script GUID; Unity may ignore the script: $taskMetaPath"
    }
    if ([IO.File]::ReadAllText($taskFile.FullName) -match '\b(?:ResolveOrDefault|GetFallbackTemplate|DefaultPrompt)\b') {
        throw "Embedded prompt fallback API found: $($taskFile.FullName)"
    }
}
Write-Host "PASS: $($taskRequired.Count) required release vault templates are present and nonblank; script metadata GUIDs are valid; no embedded prompt fallback API remains."
