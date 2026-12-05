# Batch 3A 核心稳健性与配置扩展测试（C-2 / C-3 / C-4 / R-2）
param([string]$Exe = (Join-Path (Split-Path $PSScriptRoot) 'plugins\firefly-pet\bin\FireflyPet.exe'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms, System.Drawing

$fail = 0
function Check($name, $ok, $info) {
  if ($ok) { "  ok   $name" } else { "  FAIL $name  $info"; $script:fail++ }
}

$Dir = Join-Path $env:TEMP ("pet-core-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
[void](New-Item -ItemType Directory -Force $Dir)

$asm = [Reflection.Assembly]::LoadFrom($Exe)
$StaticFlags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$InstFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$BF = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'

$prog = $asm.GetType('FireflyPet.Program')
$prog.GetField('DataDir', $StaticFlags).SetValue($null, $Dir)
$prog.GetField('AppDir', $StaticFlags).SetValue($null, [IO.Path]::GetDirectoryName($Exe) + '\')
$prog.GetField('TestDate', $StaticFlags).SetValue($null, $null)

$pw = $asm.GetType('FireflyPet.PetWindow')
$mini = $asm.GetType('FireflyPet.MiniJson')
$hook = $asm.GetType('FireflyPet.Hook')
$cfgT = $asm.GetType('FireflyPet.Config')
$statsT = $asm.GetType('FireflyPet.Stats')

"1) [C-2] 上下文 Token 解析、200K/1M 窗口与异步刷新"
$ctxTok = $pw.GetMethod('ContextTokens', $StaticFlags)
$ctxWin = $pw.GetMethod('ContextWindow', $StaticFlags)
$ctxRes = $pw.GetMethod('ResolveContextWindow', $StaticFlags)
$ctxPct = $pw.GetMethod('CtxPercent', $StaticFlags)
$ctxPctFor = $pw.GetMethod('CtxPercentFor', $StaticFlags)
$tryRead = $pw.GetMethod('TryReadContextUsage', $StaticFlags)

$tpSpaced = "$Dir\spaced.jsonl"
$line1m = '{"type": "assistant", "message": {"model": "claude-sonnet-4-5-20250929[1m]", "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 2000, "cache_read_input_tokens": 175000, "output_tokens": 2000 }}}'
[IO.File]::WriteAllText($tpSpaced, $line1m)
$tok = $ctxTok.Invoke($null, [object[]]@([string]$tpSpaced))
Check '兼容冒号后空白的 JSON usage 解析' ($tok -eq 180000) "got=$tok"

$argsRead = [object[]]@([string]$tpSpaced, [long]0, [string]'')
$okRead = $tryRead.Invoke($null, $argsRead)
Check 'TryReadContextUsage 提取 model 与 tokens' ($okRead -and $argsRead[1] -eq 180000 -and $argsRead[2] -eq 'claude-sonnet-4-5-20250929[1m]') "ok=$okRead tok=$($argsRead[1]) model=$($argsRead[2])"
Check 'ContextWindow(180000)=200K, ContextWindow(250000)=1M' (($ctxWin.Invoke($null, @([long]180000)) -eq 200000) -and ($ctxWin.Invoke($null, @([long]250000)) -eq 1000000)) ''
Check '1M 模型 180K token 按 1M 窗口算（18%，不误报 90%）' (($ctxRes.Invoke($null, @([long]180000, 'claude-sonnet-4-5-20250929[1m]', [long]0)) -eq 1000000) -and ($ctxPctFor.Invoke($null, @([long]180000, [long]1000000)) -eq 18)) ''
Check 'Config.ContextWindow > 0 覆盖自动窗口' ($ctxRes.Invoke($null, @([long]100000, 'claude-sonnet-4-5', [long]500000)) -eq 500000) ''

"2) [C-3] MiniJson 边界、Hook 零 System.Web.Extensions、TrimEvents 边界"
$parse = $mini.GetMethod('Parse', $StaticFlags)
$write = $mini.GetMethod('Write', $StaticFlags)
$badInputs = @('', '{', '{"a":', '{"a":1', '[1,', '"unterminated', '"\u12', 'abc', '{"a": [}')
$allSafe = $true
foreach ($b in $badInputs) {
  $res = $parse.Invoke($null, @($b))
  if ($null -ne $res) { $allSafe = $false }
}
Check 'MiniJson.Parse 畸形截断输入返回 null 且不抛异常' $allSafe ''
$nanOut = $write.Invoke($null, @([double]::NaN))
$infOut = $write.Invoke($null, @([double]::PositiveInfinity))
$ninfOut = $write.Invoke($null, @([double]::NegativeInfinity))
Check 'MiniJson.Write NaN/Infinity 输出 0（合法 JSON）' ($nanOut -eq '0' -and $infOut -eq '0' -and $ninfOut -eq '0') "$nanOut|$infOut|$ninfOut"

[IO.File]::WriteAllText((Join-Path $Dir 'config.json'), '{"AutoStart":false,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"HideInFullscreen":false,"BreakReminder":false,"Festive":false}')
$readAuto = $hook.GetMethod('ReadAutoStart', $StaticFlags)
Check 'Hook.ReadAutoStart 通过 MiniJson 读取 AutoStart=false' ($readAuto.Invoke($null, $null) -eq $false) ''
[IO.File]::WriteAllText((Join-Path $Dir 'config.json'), '{"AutoStart":true,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"HideInFullscreen":false,"BreakReminder":false,"Festive":false}')
Check 'Hook.ReadAutoStart 读取 AutoStart=true' ($readAuto.Invoke($null, $null) -eq $true) ''

$trim = $hook.GetMethod('TrimEvents', $StaticFlags)
$noNlFile = "$Dir\events_nonl.jsonl"
[IO.File]::WriteAllBytes($noNlFile, [Text.Encoding]::ASCII.GetBytes(('x' * (1100 * 1024))))
$trim.Invoke($null, [object[]]@([string]$noNlFile))
Check 'TrimEvents 最后 128KB 无换行时不留半行坏数据（长度归 0）' ((Get-Item $noNlFile).Length -eq 0) (Get-Item $noNlFile).Length

$okTrimFile = "$Dir\events_ok.jsonl"
$oneLine = ('{"ev":"PostToolUse","sid":"s1","pad":"' + ('a' * 1000) + '"}' + "`n")
$sb = New-Object Text.StringBuilder
for ($i = 0; $i -lt 1100; $i++) { [void]$sb.Append($oneLine) }
[IO.File]::WriteAllText($okTrimFile, $sb.ToString())
$trim.Invoke($null, [object[]]@([string]$okTrimFile))
$trimmed = [IO.File]::ReadAllText($okTrimFile)
Check 'TrimEvents 正常多行截断到 <=128KB 且从完整行起始' ((Get-Item $okTrimFile).Length -le 128 * 1024 -and $trimmed.StartsWith('{"ev":')) (Get-Item $okTrimFile).Length

"3) [C-4] 日志双文件轮转与 SyncInstall 并发锁"
$logFile = Join-Path $Dir 'pet.log'
[IO.File]::WriteAllText($logFile, ('L' * (260 * 1024)))
$prog.GetMethod('Log', $StaticFlags).Invoke($null, @('after-rotate-entry'))
$bakFile = Join-Path $Dir 'pet.log.1'
Check 'Program.Log 超 256KB 轮转为 pet.log.1 并继续写入新日志' ((Test-Path $bakFile) -and (Get-Item $bakFile).Length -gt 256 * 1024 -and ([IO.File]::ReadAllText($logFile) -like '*after-rotate-entry*')) ''

"4) [C-2/C-3/C-4/R-2] PetWindow 运行时集成验证"
[IO.File]::WriteAllText((Join-Path $Dir 'config.json'), '{"AutoStart":false,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"HideInFullscreen":false,"BreakReminder":false,"Festive":false}')
$tToday = [datetime]::Today.ToString('yyyy-MM-dd')
[IO.File]::WriteAllText((Join-Path $Dir 'stats.json'), "{`"Xp`":100,`"Completes`":5,`"FirstMet`":`"2026-10-01`",`"Today`":`"$tToday`",`"History`":[]}")

$w = [Activator]::CreateInstance($pw, $BF, $null, @($false), $null)
$w.Show()
function F($n) { $pw.GetField($n, $BF).GetValue($w) }
function SetF($n, $v) { $pw.GetField($n, $BF).SetValue($w, $v) }
function M($n, $a) { $pw.GetMethod($n, $BF).Invoke($w, $a) }
function Bubble { (F 'bubbleText').Text }
$st = F 'stats'; $cfg = F 'cfg'

# FileSystemWatcher 初始化
Check 'FileSystemWatcher 已启动监听 events.jsonl' ($null -ne (F 'eventsWatcher') -and (F 'eventsWatcher').EnableRaisingEvents) ''

# 异步 RefreshCtx + 1M 模型不误报 + 200K 模型告警
$tp200k = "$Dir\m200k.jsonl"
$line200k = '{"type":"assistant","message":{"model":"claude-sonnet-4-5-20250929","usage":{"input_tokens":1000,"cache_read_input_tokens":179000,"output_tokens":500}}}'
[IO.File]::WriteAllText($tp200k, $line200k)

SetF 'asyncCtx' $true
$sessMap = F 'sessions'
$sessT = $asm.GetType('FireflyPet.Session')
$s1 = [Activator]::CreateInstance($sessT, $true)
$s1.State = 'review'; $s1.Last = [datetime]::Now; $s1.Transcript = $tpSpaced; $s1.Project = 'demo'
$sessMap['S_1M'] = $s1
M 'RefreshCtx' @($s1, $true)

# 用短 DispatcherFrame 等待 ThreadPool + BeginInvoke 完成
$swWait = [Diagnostics.Stopwatch]::StartNew()
while ($s1.CtxTokens -eq 0 -and $swWait.ElapsedMilliseconds -lt 2000) {
  $frame = New-Object System.Windows.Threading.DispatcherFrame
  [void]$w.Dispatcher.BeginInvoke([System.Windows.Threading.DispatcherPriority]::Background, [Action]{ $frame.Continue = $false })
  [System.Windows.Threading.Dispatcher]::PushFrame($frame)
  Start-Sleep -Milliseconds 10
}
Check '异步 RefreshCtx 写回 1M 模型 CtxTokens/CtxLimit 且 18% 不误报' ($s1.CtxTokens -eq 180000 -and $s1.CtxLimit -eq 1000000 -and $null -eq (F 'ctxWarnSession')) "tok=$($s1.CtxTokens) lim=$($s1.CtxLimit)"

$s2 = [Activator]::CreateInstance($sessT, $true)
$s2.State = 'review'; $s2.Last = [datetime]::Now; $s2.Transcript = $tp200k; $s2.Project = 'demo2'
$sessMap['S_200K'] = $s2
M 'RefreshCtx' @($s2, $true)
$swWait.Restart()
while ($s2.CtxTokens -eq 0 -and $swWait.ElapsedMilliseconds -lt 2000) {
  $frame = New-Object System.Windows.Threading.DispatcherFrame
  [void]$w.Dispatcher.BeginInvoke([System.Windows.Threading.DispatcherPriority]::Background, [Action]{ $frame.Continue = $false })
  [System.Windows.Threading.Dispatcher]::PushFrame($frame)
  Start-Sleep -Milliseconds 10
}
Check '异步 RefreshCtx 写回 200K 模型（90%）并排队快满提醒' ($s2.CtxTokens -eq 180500 -and $s2.CtxLimit -eq 200000 -and $null -ne (F 'ctxWarnSession')) "tok=$($s2.CtxTokens) lim=$($s2.CtxLimit)"
SetF 'asyncCtx' $false
$sessMap.Clear()

# C-3 PollEvents 放宽 10000ms 实时反馈窗口 & C-4 刷盘防抖
# 先结算已有成就不干扰防抖测试
M 'CheckFeats' @($false)
M 'SaveStats' $null
$statsFile = Join-Path $Dir 'stats.json'
$mt0 = (Get-Item $statsFile).LastWriteTimeUtc
Start-Sleep -Milliseconds 30
SetF 'lastStatsSave' ([datetime]::UtcNow)
SetF 'statsDirty' $false; SetF 'statsUrgent' $false
$ts7s = [long]([datetime]::UtcNow.AddSeconds(-7) - [datetime]'1970-01-01').TotalMilliseconds
$evLine = "{`"ts`":$ts7s,`"ev`":`"PreToolUse`",`"sid`":`"S_LIVE`",`"cwd`":`"proj`",`"tool`":`"Read`",`"detail`":`"a.cs`"}"
[IO.File]::WriteAllText((Join-Path $Dir 'events.jsonl'), $evLine + "`n")
M 'PollEvents' $null
Check 'PollEvents 7 秒前事件仍触发实时气泡（10s 窗口）' ((Bubble) -like '*a.cs*') (Bubble)
Check 'PollEvents 处理完毕后清理 processingFile' (-not (Test-Path (Join-Path $Dir 'events.processing.jsonl'))) ''
Check '普通工具事件节流防抖：12s 内不立刻刷盘' ((F 'statsDirty') -eq $true -and (Get-Item $statsFile).LastWriteTimeUtc -eq $mt0) ''

# 超过 12s 后 FlushDirtyStats 刷盘
SetF 'lastStatsSave' ([datetime]::UtcNow.AddSeconds(-15))
M 'FlushDirtyStats' @($false)
$mt1 = (Get-Item $statsFile).LastWriteTimeUtc
Check '超过 12 秒后 FlushDirtyStats 自动落盘' ((F 'statsDirty') -eq $false -and $mt1 -gt $mt0) ''

# Stop 事件立即落盘
Start-Sleep -Milliseconds 30
SetF 'lastStatsSave' ([datetime]::UtcNow)
$tsNow = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds
[IO.File]::WriteAllText((Join-Path $Dir 'events.jsonl'), "{`"ts`":$tsNow,`"ev`":`"Stop`",`"sid`":`"S_LIVE`",`"cwd`":`"proj`"}`n")
M 'PollEvents' $null
$mt2 = (Get-Item $statsFile).LastWriteTimeUtc
Check 'Stop 事件立即落盘（不等待 12 秒）' ((F 'statsDirty') -eq $false -and $mt2 -gt $mt1) ''

# 无参 SaveStats() 反射兼容
$saveM = $pw.GetMethod('SaveStats', $InstFlags)
Check '无参 SaveStats() 反射调用无重载歧义' ($null -ne $saveM -and $saveM.GetParameters().Length -eq 0) ''

# C-4 CheckStale 清理 >24h idle 会话 & endedSessions 限制 <=200
$sOld = [Activator]::CreateInstance($sessT, $true)
$sOld.State = 'idle'; $sOld.Last = [datetime]::Now.AddHours(-25)
$sFresh = [Activator]::CreateInstance($sessT, $true)
$sFresh.State = 'idle'; $sFresh.Last = [datetime]::Now.AddHours(-2)
$sessMap.Clear()
$sessMap['OLD_25H'] = $sOld; $sessMap['NEW_2H'] = $sFresh
$ended = F 'endedSessions'
$ended.Clear()
for ($i = 0; $i -lt 230; $i++) { $ended["E$i"] = [datetime]::Now.AddMinutes(-$i) }
M 'CheckStale' @([datetime]::Now)
Check 'CheckStale 清理超过 24 小时无活动 idle 会话并保留近期会话' ((-not $sessMap.ContainsKey('OLD_25H')) -and $sessMap.ContainsKey('NEW_2H')) ''
Check 'endedSessions 自动裁剪至 <= 200 条' ($ended.Count -le 200) $ended.Count

# R-2 Config 新字段默认值 & StuckMinutes 生效
Check 'Config 新字段默认值（ContextWindow=0, BreakMinutes=50, StuckMinutes=10）' ($cfg.ContextWindow -eq 0 -and $cfg.BreakMinutes -eq 50 -and $cfg.StuckMinutes -eq 10) "$($cfg.ContextWindow)/$($cfg.BreakMinutes)/$($cfg.StuckMinutes)"
$cfg.StuckMinutes = 3
$sStuck = [Activator]::CreateInstance($sessT, $true)
$sStuck.State = 'running'; $sStuck.Last = [datetime]::Now.AddMinutes(-4); $sStuck.StuckWarned = $false
$sessMap.Clear(); $sessMap['STUCK'] = $sStuck
M 'CheckStale' @([datetime]::Now)
Check 'Config.StuckMinutes=3 生效（4 分钟即卡住提醒）' ($sStuck.StuckWarned -and (Bubble) -like '*3 分钟没动静*') (Bubble)

# R-2 右键菜单：4K 缩放 125%/150% 与 外观/皮肤 子菜单
$menu = M 'BuildMenu' $null
$sizeItem = $null; $skinItem = $null
foreach ($mi in $menu.Items) {
  if ($mi -is [System.Windows.Controls.MenuItem]) {
    if ($mi.Header -eq '大小') { $sizeItem = $mi }
    if ($mi.Header -eq '外观 / 皮肤') { $skinItem = $mi }
  }
}
$sizeHeaders = @(); if ($sizeItem) { foreach ($sub in $sizeItem.Items) { $sizeHeaders += [string]$sub.Header } }
Check '右键「大小」含 125% 与 150% 两档' (($sizeHeaders -join '|') -like '*125%*' -and ($sizeHeaders -join '|') -like '*150%*') ($sizeHeaders -join ',')
$skinHeaders = @(); if ($skinItem) { foreach ($sub in $skinItem.Items) { $skinHeaders += [string]$sub.Header } }
Check '右键「外观 / 皮肤」扫描出默认精灵表' (($skinHeaders -join '|') -like '*firefly-spritesheet*') ($skinHeaders -join ',')

# SwitchSkin 校验非法图不破坏配置
$badPng = "$Dir\tiny.png"
$bmpSmall = New-Object System.Drawing.Bitmap(16, 16)
$bmpSmall.Save($badPng, [System.Drawing.Imaging.ImageFormat]::Png)
$bmpSmall.Dispose()
$swRes = M 'SwitchSkin' ([object[]]@([string]$badPng))
Check 'SwitchSkin 拒绝尺寸不足的 PNG 且不破坏当前配置' ((-not $swRes) -and $cfg.Spritesheet -eq 'firefly-spritesheet.png') $cfg.Spritesheet

# R-2 Program.Today 全链路一致（--test-date）
$simDate = [datetime]'2026-08-15'
$prog.GetField('TestDate', $StaticFlags).SetValue($null, [Nullable[datetime]]$simDate)
$st.LastActiveDay = '2026-08-14'; $st.Streak = 7
Check 'Stats.CurrentStreak 遵循 Program.Today' ($st.CurrentStreak() -eq 7) $st.CurrentStreak()
$repT = $asm.GetType('FireflyPet.ReportWindow')
$rw = [Activator]::CreateInstance($repT, @($st, '流萤', 'day'))
$firstText = $rw.Body.Children[0].Text
$rw.Close()
Check 'ReportWindow 标题遵循 Program.Today（8月15日）' ($firstText -like '*8月15日*') $firstText
$prog.GetField('TestDate', $StaticFlags).SetValue($null, $null)

$w.Close()
Check '窗口关闭后 FileSystemWatcher 已释放置空' ($null -eq (F 'eventsWatcher')) ''
Remove-Item -Recurse -Force $Dir -ErrorAction SilentlyContinue

if ($fail -eq 0) { "全部通过" } else { "$fail 项失败"; exit 1 }
