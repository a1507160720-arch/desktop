param([Parameter(Mandatory)][string]$Directory)

$ErrorActionPreference = 'Stop'
$clock = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).AddSeconds(-2).ToString('o')
$utf8 = [Text.UTF8Encoding]::new($false)
$data = Join-Path ([IO.Path]::GetFullPath($Directory)) 'demo-data'
$requests = Join-Path $data 'requests'
if (Test-Path -LiteralPath $data) { throw 'Demo target already has data.' }
$batch = '00000000000000000000000000000001'
$attachmentFolder = Join-Path $requests "attachments/$batch"
[void][IO.Directory]::CreateDirectory($attachmentFolder)
$attachment = Join-Path $attachmentFolder '1.txt'
[IO.File]::WriteAllText($attachment, '这是用于体验文件记录的合成资料。', $utf8)
$link = ([Uri]$attachment).AbsoluteUri
$started = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).AddMinutes(-10).ToString('o')
$works = @(
    [ordered]@{ id = 'demo-start'; work_id = 'demo-work'; recorded_at = $started; project = '演示项目';
        work = '整理每周公开资料'; status = '未开始'; note = '登记整理任务'; source = '合成演示';
        milestones = @(); milestone_total = 2; next = '列出核对项'; blocker = $null },
    [ordered]@{ id = 'demo-progress'; work_id = 'demo-work'; recorded_at = $clock; project = '演示项目';
        work = '整理每周公开资料'; status = '进行中'; note = '已完成初步核对，等待复查'; source = '合成演示';
        milestones = @('列出核对项'); milestone_total = 2; next = '复查摘要'; blocker = $null; link = $link }
)
$handoff = [ordered]@{ id = 'demo-handoff'; work_id = 'demo-request'; recorded_at = $clock; project = '人工';
    work = '复查资料摘要'; status = '待转交'; note = '核对随附的演示文档并登记回执。'; source = 'demo-work';
    milestones = @(); milestone_total = $null; next = $null; blocker = $null;
    request_attachments = @(@{ name = '演示资料.txt'; storage_key = "$batch/1.txt"; bytes = (Get-Item -LiteralPath $attachment).Length }) }
[IO.File]::WriteAllLines((Join-Path $data 'events.jsonl'), [string[]]@($works | ForEach-Object { $_ | ConvertTo-Json -Depth 8 -Compress }), $utf8)
[IO.File]::WriteAllLines((Join-Path $requests 'events.jsonl'), [string[]]@(($handoff | ConvertTo-Json -Depth 8 -Compress)), $utf8)
Write-Output $data
