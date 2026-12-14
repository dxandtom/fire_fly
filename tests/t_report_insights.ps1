# powershell -NoProfile -STA -File tests\t_report_insights.ps1 -Exe <编译产物>
# 只在内存中构造报告，从不 Show 窗口或启动程序入口。
param([string]$Exe = "$PSScriptRoot\..\plugins\firefly-pet\bin\FireflyPet.exe")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Exe).Path)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$dateField = $asm.GetType('FireflyPet.Program').GetField('TestDate', $flags)
$saved = $dateField.GetValue($null)
$view = $null

function Assert-Insight([bool]$ok, [string]$name) {
    if (-not $ok) { throw "FAIL $name" }
    Write-Output "OK $name"
}

function Get-InsightNodes {
    $queue = [Collections.Queue]::new()
    $queue.Enqueue($view.Body)
    while ($queue.Count -gt 0) {
        $node = $queue.Dequeue()
        $node
        foreach ($child in [Windows.LogicalTreeHelper]::GetChildren($node)) {
            if ($child -is [Windows.DependencyObject]) { $queue.Enqueue($child) }
        }
    }
}

function Get-InsightText {
    (Get-InsightNodes | Where-Object { $_ -is [Windows.Controls.TextBlock] } |
        ForEach-Object { $_.Text }) -join '|'
}

function Add-SampleDay([string]$date, [int]$count, [int]$duration) {
    $row = [Activator]::CreateInstance($asm.GetType('FireflyPet.DayStat'))
    $row.Day = $date
    $row.Completes = $count
    $row.ClaudeSeconds = $duration
    $sample.History.Add($row)
    return $row
}

try {
    $dateField.SetValue($null, [Nullable[datetime]]([datetime]::new(2025, 3, 31)))
    $sample = [Activator]::CreateInstance($asm.GetType('FireflyPet.Stats'))
    $sample.FirstMet = $sample.HistoryFrom = '2023-01-01'
    $sample.Today = '2025-03-31'
    $previous = Add-SampleDay '2025-02-28' 56 3360
    Assert-Insight ($null -eq $previous.HourSeconds -and $null -eq $sample.TodayHourSeconds) '旧档小时数组默认空'
    $null = Add-SampleDay '2024-12-31' 56 0
    $null = Add-SampleDay '2025-04-01' 9001 0
    $null = Add-SampleDay '2025-03-31' 9002 0
    $recent = Add-SampleDay '2025-03-30' 29 1680
    $recent.HourSeconds = [int[]]::new(24)
    $recent.HourSeconds[9] = 120
    $recent.HourSeconds[16] = 60
    $sample.TodayCompletes = 2
    $sample.TodayTools = 4
    $sample.TodayClaudeSeconds = 180
    $sample.TodayHourSeconds = [int[]]::new(24)
    $sample.TodayHourSeconds[9] = 120
    $sample.TodayHourSeconds[12] = 60
    $sample.TodayByAppCompletes['codex'] = 2
    $sample.TodayByAppTools['claude'] = 4
    $sample.Achievements.Add('first_task')
    $sample.MilestoneDates['feat:first_task'] = '2025-03-29'
    $sample.MilestoneDates['feat:streak_3'] = '2025-03-28'
    $sample.MilestoneDates['lv15'] = '2025-03-27'
    $sample.Treasures['shard'] = 1
    $sample.MilestoneDates['treasure:shard'] = '2025-04-01'
    $view = [Activator]::CreateInstance($asm.GetType('FireflyPet.ReportWindow'), @($sample, '流萤', 'month'))
    $month = Get-InsightText
    Assert-Insight ($month -like '*本期 31 天 · 日均 1 个任务，工作 1 分钟*' -and
        $month -like '*上月同期 28 天 · 日均 2 个任务，工作 2 分钟*') '不等长月份比较自然日均值'
    Assert-Insight ($month -like '*成长里程碑 · 1 项*' -and $month -like '*3月29日*点亮成就*') '只列有依据的当月成就'
    Assert-Insight ($month -like '*09:00–10:00*累计 4 分钟*' -and $month -like '*仅统计有分时记录的 6 分钟*') '小时累计含今日，缺失时长不分摊'
    Assert-Insight ($month -like '*Codex 2 任务*' -and $month -like '*来源未记录 29 任务*') '历史来源差额单列'
    Assert-Insight ($month -like '*保留期内单日纪录*' -and $month -like '*2025-02-28*' -and
        $month -notmatch '9001|9002|2024-12-31') '留存纪录跨月，并列取最近，排除未来和重复行'
    $view.ShowPeriod('recent7')
    $daily = @(Get-InsightNodes | Where-Object {
        $_ -is [Windows.Controls.DockPanel] -and $_.ToolTip -like '2025年*月*日 周*'
    })
    Assert-Insight ($daily.Count -eq 7 -and $daily[6].ToolTip -like '*完成 2 个任务*一起工作 3 分钟*' -and
        (Get-InsightText) -like '*任务与工作时长趋势*') '最近七天整列悬停保留两项指标'
    $view.ShowPeriod('year')
    $year = Get-InsightText
    Assert-Insight ($year -like '*本期 90 天 · 日均*' -and $year -like '*去年同期 91 天 · 日均*') '跨过上年闰日'
    $sample.HistoryFrom = ''
    $sample.TodayHourSeconds = $null
    $recent.HourSeconds = [int[]]::new(2)
    $sample.MilestoneDates['feat:first_task'] = '2025-02-30'
    $view.ShowPeriod('month')
    $old = Get-InsightText
    Assert-Insight ($old -notmatch '上月同期|点亮成就|09:00' -and $old -like '*暂无分时记录*') '旧档无推测，忽略畸形数组和日期'
} finally {
    if ($null -ne $view) { $view.Close() }
    $dateField.SetValue($null, $saved)
}
