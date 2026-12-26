# 陪伴报告四个时段、窗口复用、悬停不消耗每日总结、会话一览关闭不报错
# 用法：powershell -NoProfile -STA -File tests\t_report.ps1（只用临时数据目录，不碰真实数据）
param([string]$Exe = "$PSScriptRoot\..\plugins\firefly-pet\bin\FireflyPet.exe", [string]$Dir = "$env:TEMP\ff-t-report", [switch]$ViewsOnly)
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
Add-Type -AssemblyName PresentationFramework
$asm = [Reflection.Assembly]::LoadFrom($Exe)
$S = [Reflection.BindingFlags]'Public,NonPublic,Static'; $I = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$prog = $asm.GetType('FireflyPet.Program')

function Get-ReportNodes($el) {
  $q = New-Object System.Collections.Queue
  $q.Enqueue($el)
  while ($q.Count -gt 0) {
    $e = $q.Dequeue()
    $e
    foreach ($c in [System.Windows.LogicalTreeHelper]::GetChildren($e)) {
      if ($c -is [System.Windows.DependencyObject]) { $q.Enqueue($c) }
    }
  }
}
function Texts($el) {
  Get-ReportNodes $el | Where-Object { $_ -is [System.Windows.Controls.TextBlock] -and $_.Text } | ForEach-Object { $_.Text }
}
function Assert-Report([bool]$ok, [string]$what) {
  if (-not $ok) { throw "陪伴报告检查未通过：$what" }
}

# -ViewsOnly 只使用内存中的合成统计，不创建桌宠、显示窗口或读写存档。
function Test-ReportViews {
  $dateField = $prog.GetField('TestDate', $S)
  $originalDate = $dateField.GetValue($null)
  $report = $book = $null
  try {
    $dateField.SetValue($null, [Nullable[datetime]]([datetime]::new(2024, 2, 29)))
    $sample = [Activator]::CreateInstance($asm.GetType('FireflyPet.Stats'))
    $sample.Today = '2024-02-29'
    $sample.FirstMet = $sample.HistoryFrom = '2023-01-01'
    $sample.TodayCompletes = 4
    $sample.TodayTools = 8
    $sample.TodayByAppCompletes = [Collections.Generic.Dictionary[string,int]]::new()
    $sample.TodayByAppCompletes['claude'] = 1
    $sample.TodayByAppCompletes['codex'] = 2
    $sample.TodayByAppCompletes['antigravity'] = 1
    $dayType = $asm.GetType('FireflyPet.DayStat')
    $data = @{
      '2023-02-28' = 8; '2023-03-01' = 900
      '2024-01-29' = 7; '2024-01-30' = 90
      '2024-02-19' = 5; '2024-02-22' = 6; '2024-02-23' = 11
      '2024-02-25' = 2; '2024-02-26' = 3; '2024-02-29' = 999
      '2024-03-01' = 20; 'bad-date' = 100
    }
    foreach ($key in $data.Keys) {
      $row = [Activator]::CreateInstance($dayType)
      $row.Day = $key
      $row.Completes = $data[$key]
      $sample.History.Add($row)
    }
    $sample.History.Add($null)
    $report = [Activator]::CreateInstance($asm.GetType('FireflyPet.ReportWindow'), @($sample, '流萤', 'day'))
    $day = (Texts $report.Body) -join '|'
    Assert-Report ($day -like '*2月29日 周四*' -and $day -like '*按端分布：*Codex 2 任务*' -and
      $day -like '*Claude 1 任务*' -and $day -like '*Antigravity 1 任务*') '今天与三端任务'
    $report.ShowPeriod('recent7')
    $rolling = (Texts $report.Body) -join '|'
    Assert-Report ($rolling -like '*最近 7 天*2月23日*2月29日*' -and $rolling -like '*前 7 天*完成 11 个任务*本期多 9 个任务*') '最近 7 天包含今天，实时计数覆盖同日旧行'
    $report.ShowPeriod('week')
    $week = (Texts $report.Body) -join '|'
    Assert-Report ($week -like '*本周*2月26日*3月3日*自然周*' -and $week -like '*上周同期*2月19日*2月22日*完成 11 个任务*本期少 4 个任务*') '自然周只对比到周四'
    $report.ShowPeriod('month')
    $month = (Texts $report.Body) -join '|'
    Assert-Report ($month -like '*上月同期*1月29日*完成 7 个任务*') '月报排除上月 30 日及之后'
    $cols = @(Get-ReportNodes $report.Body | Where-Object { $_ -is [Windows.Controls.DockPanel] -and $_.ToolTip })
    Assert-Report ($cols.Count -eq 29 -and $cols[27].Background -ne $null -and $cols[27].ToolTip -like '*2月28日 周三*完成 0 个任务*' -and
      $cols[28].ToolTip -like '*2月29日 周四*完成 4 个任务*8 次工具*') '闰月可悬停整列，零任务也能查看'
    $report.ShowPeriod('year')
    $year = (Texts $report.Body) -join '|'
    Assert-Report ($year -like '*年度陪伴日历*' -and $year -like '*去年同期*2月28日*完成 8 个任务*') '去年同期截止 2 月 28 日'
    $cells = @(Get-ReportNodes $report.Body | Where-Object { $_ -is [Windows.Controls.Border] -and $_.ToolTip -like '2024年*月*日 周*' })
    Assert-Report ($cells.Count -eq 366 -and $cells[59].ToolTip -like '*完成 4 个任务*' -and $cells[60].ToolTip -like '*尚未到来*') '日历含闰日，不展示未来记录'

    $sample.HistoryFrom = '2024-02-20'
    $report.ShowPeriod('week')
    Assert-Report (((Texts $report.Body) -join '|') -notlike '*上周同期*') '上周覆盖不足，即使有零散记录也隐藏对比'
    $sample.HistoryFrom = ''
    $report.ShowPeriod('month')
    $old = (Texts $report.Body) -join '|'
    $tips = @(Get-ReportNodes $report.Body | Where-Object { $_ -is [Windows.Controls.DockPanel] -and $_.ToolTip })
    Assert-Report ($old -notlike '*上月同期*' -and $tips[27].ToolTip -like '*暂无记录*' -and $tips[25].ToolTip -like '*完成 3 个任务*') '旧档区分未知日期和已有记录'

    $sample.Xp = $asm.GetType('FireflyPet.Growth').GetMethod('TotalXp', $S).Invoke($null, @(15))
    $sample.Achievements.Add('first_task')
    $sample.Achievements.Add('streak_3')
    $sample.Treasures['shard'] = 3
    $sample.Treasures['mint'] = 0
    $sample.MilestoneDates['lv15'] = '2024-02-27'
    $sample.MilestoneDates['feat:first_task'] = '2024-02-26'
    $sample.MilestoneDates['feat:streak_3'] = '2024-02-30'
    $sample.MilestoneDates['treasure:shard'] = '2024-02-25'
    $book = [Activator]::CreateInstance($asm.GetType('FireflyPet.HandbookWindow'), @($sample, '流萤'))
    $handbook = (Texts $book.Body) -join '|'
    Assert-Report ($handbook -like '*收藏品图鉴*' -and $handbook -like '*已收集 1 / *共 3 件*' -and $handbook -like '*成就徽章*' -and
      $handbook -like '*已解锁 2 / *个成就*') '正数量去重，锁定和已解锁状态分开'
    $timeline = $book.Body.Children | Where-Object { $_ -is [Windows.Controls.Border] -and
      ((Texts $_) -contains '日期未知') } | Select-Object -First 1
    $events = (Texts $timeline) -join '|'
    Assert-Report ($events -like '*2024-02-27*升到 Lv.15*2024-02-26*点亮成就*初次合作*2024-02-25*第一次收到*萤火碎片*' -and
      $events -like '*日期未知*三日之约*' -and $events -notlike '*2024-02-30*') '时间轴按真实日期倒序，无效日期不冒充首次日期'
    $sample.MilestoneDates = $null
    $book.Refresh()
    $legacy = (Texts $book.Body) -join '|'
    Assert-Report ($legacy -like '*日期未知*' -and $legacy -like '*第一次收到*萤火碎片*' -and $legacy -notlike '*2024-02-27*') '旧版无日期仍保留已达成事实'
    'PASS 陪伴报告、年度日历、收藏品、成就与时间轴'
  } finally {
    if ($null -ne $book) { $book.Close() }
    if ($null -ne $report) { $report.Close() }
    $dateField.SetValue($null, $originalDate)
  }
}
Test-ReportViews
if ($ViewsOnly) { return }

# 原集成冒烟测试
if (Test-Path $Dir) { Remove-Item -Recurse -Force $Dir }
New-Item -ItemType Directory $Dir | Out-Null
$today = Get-Date
$fmt = 'yyyy-MM-dd'
$hist = @()
foreach ($daysAgo in 1, 2, 3, 8, 9, 20, 40, 100) {
  $d = $today.AddDays(-$daysAgo).ToString($fmt)
  $hist += "{`"Day`":`"$d`",`"Completes`":$($daysAgo % 7 + 1),`"Tools`":$($daysAgo * 3),`"Prompts`":$($daysAgo % 4 + 1)}"
}
$t = $today.ToString($fmt)
[IO.File]::WriteAllText("$Dir\stats.json", "{`"Xp`":800,`"Completes`":50,`"Prompts`":60,`"Tools`":900,`"Pats`":30,`"FirstMet`":`"2026-10-01`",`"Today`":`"$t`",`"TodayCompletes`":4,`"TodayTools`":20,`"TodayPrompts`":5,`"TodayPats`":2,`"LastActiveDay`":`"$t`",`"Streak`":3,`"BestStreak`":5,`"History`":[" + ($hist -join ',') + "]}")
[IO.File]::WriteAllText("$Dir\config.json", '{"AutoStart":false,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"HideInFullscreen":false,"BreakReminder":false}')
$prog.GetField('DataDir', $S).SetValue($null, $Dir)
$prog.GetField('AppDir', $S).SetValue($null, [IO.Path]::GetDirectoryName($Exe) + '\')
$pw = $asm.GetType('FireflyPet.PetWindow')
$w = [Activator]::CreateInstance($pw, $I, $null, @($false), $null)
$st = $pw.GetField('stats', $I).GetValue($w)

# 1) 报告窗口四个时段
$pw.GetMethod('OpenReport', $I).Invoke($w, @('day'))
$rw = $pw.GetField('report', $I).GetValue($w)
foreach ($p in 'day', 'week', 'month', 'year') {
  $rw.ShowPeriod($p)
  $tx = Texts $rw.Body | Where-Object { $_.Length -gt 2 }
  "[$p] " + (($tx | Select-Object -First 9) -join ' | ')
}
$pw.GetMethod('OpenReport', $I).Invoke($w, @('year')); "reuse same window: " + [object]::ReferenceEquals($rw, $pw.GetField('report', $I).GetValue($w))
$rw.Close(); "after close field null: " + ($null -eq $pw.GetField('report', $I).GetValue($w))
# 2) 悬停不再消耗每日总结，点击才说
$prog.GetField('TestHour', $S).SetValue($null, 19)
$pw.GetMethod('OnEnter', $I).Invoke($w, @($null, $null)); "after hover SummaryDay=[" + $st.SummaryDay + "]"
$pw.GetMethod('OnClick', $I).Invoke($w, $null); "after click SummaryDay=[" + $st.SummaryDay + "] bubble=" + $pw.GetField('bubbleText', $I).GetValue($w).Text
# 3) 会话一览：激活后关闭，不应抛异常
$pw.GetMethod('OpenSessions', $I).Invoke($w, $null)
$sw = $pw.GetField('sessionsWin', $I).GetValue($w)
$sw.Activate() | Out-Null
try { $sw.Close(); "sessions close ok" } catch { "sessions close error: " + $_.Exception.InnerException.Message }
$log = "$Dir\pet.log"; if (Test-Path $log) { "log: " + ((Get-Content $log -Encoding UTF8 | Select-Object -First 1)) } else { "log: none" }
$w.Close()
Remove-Item -Recurse -Force $Dir -EA SilentlyContinue
