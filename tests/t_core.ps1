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
# 清掉构造时的欢迎气泡（importance=1），避免 Batch C 气泡优先级规则拦截 Read 工具动态（importance=0）
SetF 'bubbleSticky' $false; SetF 'bubbleUntil' ([datetime]::MinValue); M 'ClearBubbleQueue' $null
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
# 单独测卡住提醒，结束前一项 Stop 的 5 秒阅读期。
SetF 'bubbleUntil' ([datetime]::MinValue); SetF 'bubbleHover' $false; M 'ClearBubbleQueue' $null
$pw.GetField('featQueue', $BF).GetValue($w).Clear(); $pw.GetField('announce', $BF).GetValue($w).Clear()
M 'CheckStale' @([datetime]::Now)
Check 'Config.StuckMinutes=3 生效（4 分钟即卡住提醒）' ($sStuck.StuckWarned -and (Bubble) -like '*3 分钟没动静*') (Bubble)

# R-2 右键菜单：4K 缩放 125%/150% 与 外观/皮肤 子菜单（递归兼容二级折叠菜单）
function Collect-MenuItems($items) {
  $out = @()
  foreach ($it in $items) {
    if ($it -is [System.Windows.Controls.MenuItem]) {
      $out += $it
      if ($it.Items.Count -gt 0) { $out += Collect-MenuItems $it.Items }
    }
  }
  return $out
}
$menu = M 'BuildMenu' $null
$flatMenu = Collect-MenuItems $menu.Items
$sizeItem = $flatMenu | Where-Object { $_.Header -eq '大小' } | Select-Object -First 1
$skinItem = $flatMenu | Where-Object { $_.Header -eq '外观 / 皮肤' } | Select-Object -First 1
$sizeHeaders = @(); if ($sizeItem) { foreach ($sub in $sizeItem.Items) { $sizeHeaders += [string]$sub.Header } }
Check '右键「大小」含 125% 与 150% 两档' (($sizeHeaders -join '|') -like '*125%*' -and ($sizeHeaders -join '|') -like '*150%*') ($sizeHeaders -join ',')
$skinHeaders = @(); if ($skinItem) { foreach ($sub in $skinItem.Items) { $skinHeaders += [string]$sub.Header } }
Check '内置皮肤按经典、便装、制服置顶且默认勾选经典动作' ($skinHeaders.Count -ge 3 -and
  ($skinHeaders[0..2] -join '|') -ceq '流萤 · 经典动作|流萤 · 日常便装|流萤 · 航行学院制服' -and
  ($skinHeaders[0..2] -join '|') -notmatch 'V3|firefly-spritesheet' -and
  $skinHeaders -notcontains 'firefly-spritesheet' -and $skinItem.Items[0].IsChecked -and
  $skinItem.Items[0].Tag -ceq 'firefly-classic.png') ($skinHeaders -join ',')

# SwitchSkin 校验非法图不破坏配置
$badPng = "$Dir\tiny.png"
$bmpSmall = New-Object System.Drawing.Bitmap(16, 16)
$bmpSmall.Save($badPng, [System.Drawing.Imaging.ImageFormat]::Png)
$bmpSmall.Dispose()
$swRes = M 'SwitchSkin' ([object[]]@([string]$badPng))
Check 'SwitchSkin 拒绝绝对路径且不破坏默认配置' ((-not $swRes) -and $cfg.Spritesheet -ceq 'firefly-classic.png') $cfg.Spritesheet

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

"5) [v1.8.0 Batch B] 路径规范化与三端上下文解析"
$normPath = $pw.GetMethod('NormalizeWinPath', $StaticFlags)
$tryReadEx = $pw.GetMethod('TryReadContextUsageEx', $StaticFlags)
$ctxResEx = $pw.GetMethod('ResolveContextWindowEx', $StaticFlags)
Check 'NormalizeWinPath 剥离 \\?\ 与 //?/ 前缀、统一斜杠并去空白' (($normPath.Invoke($null, @('  \\?\C:\foo\bar.jsonl  ')) -eq 'C:\foo\bar.jsonl') -and ($normPath.Invoke($null, @('//?/D:/x/y.jsonl')) -eq 'D:\x\y.jsonl')) ''
Check 'NormalizeWinPath 剥离 \\?\UNC\ 与 //?/unc/ 前缀' (($normPath.Invoke($null, @('\\?\UNC\srv\share\a.jsonl')) -eq '\\srv\share\a.jsonl') -and ($normPath.Invoke($null, @('//?/unc/srv/share/b.jsonl')) -eq '\\srv\share\b.jsonl')) ''
Check 'NormalizeWinPath 拒收空串与含 NUL 非法路径' (($normPath.Invoke($null, @('   ')) -eq '') -and ($normPath.Invoke($null, @("C:\a`0b.jsonl")) -eq '')) ''

$longPrefixed = '\\?\' + $tpSpaced
Check 'TryReadContextUsage 支持 \\?\ 长路径前缀' ($ctxTok.Invoke($null, @([string]$longPrefixed)) -eq 180000) ''

# 错误日志仅附带文件名，不泄漏父目录敏感路径
$secretDir = Join-Path $Dir 'secret-parent-segment'
$fakeFileAsDir = Join-Path $secretDir 'ctx-err-target.jsonl'
[void](New-Item -ItemType Directory -Force $fakeFileAsDir)
$logBefore = if (Test-Path $logFile) { (Get-Item $logFile).Length } else { 0 }
$null = $ctxTok.Invoke($null, @([string]$fakeFileAsDir))
$logTail = [IO.File]::ReadAllText($logFile).Substring($logBefore)
Check '读取上下文异常日志含文件名且不含父目录路径' (($logTail -like '*ctx-err-target.jsonl*') -and ($logTail -notlike '*secret-parent-segment*')) $logTail

# Antigravity PLANNER_RESPONSE + gemini-* 1M 窗口 + 过滤假片段
$tpAgy = "$Dir\agy.jsonl"
$agyReal = '{"type":"PLANNER_RESPONSE","model":"gemini-2.5-pro","text":"fake \"input_tokens\":999999","nested":{"model":"fake-200k","input_tokens":888888},"input_tokens":120000,"cache_read_tokens":40000,"output_tokens":2000}'
$agyFake = '{"type":"USER_INPUT","content":"{\"type\":\"PLANNER_RESPONSE\",\"input_tokens\":777777}"}'
[IO.File]::WriteAllText($tpAgy, ($agyReal, $agyFake) -join "`n")
$aArgs = [object[]]@([string]$tpAgy, [long]0, [string]'', [long]0)
$aOk = $tryReadEx.Invoke($null, $aArgs)
$aWin = $ctxResEx.Invoke($null, @([long]$aArgs[1], [string]$aArgs[2], [long]0, [long]$aArgs[3]))
Check 'Antigravity PLANNER_RESPONSE 累加顶层 token 且跳过假片段' ($aOk -and $aArgs[1] -eq 162000 -and $aArgs[2] -eq 'gemini-2.5-pro') "ok=$($aOk) tok=$($aArgs[1]) model=$($aArgs[2])"
Check 'gemini-* 模型识别为 1M 窗口（162K=16%，不误报 81%）' ($aWin -eq 1000000 -and $ctxPctFor.Invoke($null, @([long]162000, [long]$aWin)) -eq 16) "win=$aWin"
$tpAgyPartial = "$Dir\agy-partial.jsonl"
[IO.File]::WriteAllText($tpAgyPartial, '{"type":"CORTEX_STEP_TYPE_PLANNER_RESPONSE","model":"Gemini-3-Pro","input_tokens":50000}')
Check 'Antigravity 缺失 cache_read_tokens/output_tokens 按 0 计算' ($ctxTok.Invoke($null, @([string]$tpAgyPartial)) -eq 50000) ''

# Codex token_count（total_tokens 优先 + 回退不重复加 cached_input_tokens + model_context_window）
$tpCodex = "$Dir\codex.jsonl"
$codexLine = '{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":500000,"cached_input_tokens":400000,"output_tokens":10000,"total_tokens":510000},"last_token_usage":{"input_tokens":120000,"cached_input_tokens":100000,"output_tokens":2000,"total_tokens":122000},"model_context_window":258400}}}'
$codexFake = '{"type":"event_msg","payload":{"type":"user_message","text":"{\"type\":\"token_count\",\"last_token_usage\":{\"total_tokens\":999999}}"}}'
[IO.File]::WriteAllText($tpCodex, ($codexLine, $codexFake) -join "`n")
$cArgs = [object[]]@([string]$tpCodex, [long]0, [string]'', [long]0)
$cOk = $tryReadEx.Invoke($null, $cArgs)
Check 'Codex token_count 读取 last_token_usage.total_tokens 与 model_context_window' ($cOk -and $cArgs[1] -eq 122000 -and $cArgs[3] -eq 258400) "ok=$cOk tok=$($cArgs[1]) win=$($cArgs[3])"
Check 'ResolveContextWindowEx 优先 cfg.ContextWindow 其次 explicitWindow' (($ctxResEx.Invoke($null, @([long]122000, '', [long]0, [long]258400)) -eq 258400) -and ($ctxResEx.Invoke($null, @([long]122000, '', [long]400000, [long]258400)) -eq 400000)) ''

$tpCodexNoTot = "$Dir\codex-notot.jsonl"
[IO.File]::WriteAllText($tpCodexNoTot, '{"type":"token_count","info":{"last_token_usage":{"input_tokens":80000,"cached_input_tokens":60000,"output_tokens":1500},"model_context_window":258400}}')
$cNoTot = $ctxTok.Invoke($null, @([string]$tpCodexNoTot))
Check 'Codex 无 total_tokens 时取 input+output（绝不重复加 cached_input_tokens）' ($cNoTot -eq 81500) "got=$cNoTot"

$sCodex = [Activator]::CreateInstance($sessT, $true)
$sCodex.State = 'review'; $sCodex.Last = [datetime]::Now; $sCodex.Transcript = $tpCodex; $sCodex.App = 'codex'
$sessMap['S_CODEX'] = $sCodex
$cfg.ContextWindow = 0
M 'RefreshCtx' @($sCodex, $false)
Check 'RefreshCtx 写入 Codex 精确上下文上限 258400' ($sCodex.CtxTokens -eq 122000 -and $sCodex.CtxLimit -eq 258400) "$($sCodex.CtxTokens)/$($sCodex.CtxLimit)"

"6) [v1.8.0 Batch B] System DPI 统一与静态空闲降帧"
$dipSys = M 'DipScale' $null
$dipAt = M 'DipScaleAt' @([int]3000, [int]200)
Check 'DipScaleAt 与 System DipScale 一致且移除 WM_DPICHANGED WndProc' ($dipSys -eq $dipAt -and $null -eq $pw.GetMethod('WndProc', $InstFlags)) "$dipSys vs $dipAt"
SetF 'cachedDipScaleX' ([double]0.8)
M 'OnDisplaySettingsChanged' @($null, [EventArgs]::Empty)
Check 'OnDisplaySettingsChanged 使 cachedDipScaleX 立即失效' ((F 'cachedDipScaleX') -eq 0) (F 'cachedDipScaleX')

$sessMap.Clear()
SetF 'curAnim' 'idle'; SetF 'overlay' $null; $pw.GetField('overlays', $BF).GetValue($w).Clear()
SetF 'walking' $false; SetF 'throwing' $false; SetF 'dragging' $false; SetF 'pressed' $false
SetF 'perched' $false; SetF 'perchReturning' $false; SetF 'ballOn' $false; SetF 'gameOn' $false
$pw.GetField('sparks', $BF).GetValue($w).Clear(); $pw.GetField('orbiters', $BF).GetValue($w).Clear(); SetF 'squashOn' $false
SetF 'looking' $false; SetF 'lookIdx' ([int]-1)
SetF 'nightAlpha' ([double]0); SetF 'curLevel' ([int]1)
SetF 'bubbleSticky' $false; SetF 'bubbleUntil' ([datetime]::MinValue); SetF 'bubbleAlpha' ([double]0)
SetF 'bubbleHover' $false; M 'ClearBubbleQueue' $null
$tickTimer = F 'tickTimer'
M 'UpdateTickInterval' @([datetime]::Now, [double]5, 'idle')
Check '静态空闲时 tickTimer 降帧至 120ms' ($tickTimer.Interval.TotalMilliseconds -eq 120) $tickTimer.Interval.TotalMilliseconds
M 'UpdateTickInterval' @([datetime]::Now, [double]320, 'idle')
Check '离开 >=300s 时 tickTimer 降帧至 250ms' ($tickTimer.Interval.TotalMilliseconds -eq 250) $tickTimer.Interval.TotalMilliseconds
M 'WakeFrameRate' $null
Check 'WakeFrameRate 立即恢复 33ms' ($tickTimer.Interval.TotalMilliseconds -eq 33) $tickTimer.Interval.TotalMilliseconds
M 'UpdateTickInterval' @([datetime]::Now, [double]5, 'idle')
M 'Overlay' @('jumping', 1)
Check 'Overlay 触发时自动唤醒至 33ms' ($tickTimer.Interval.TotalMilliseconds -eq 33) $tickTimer.Interval.TotalMilliseconds
SetF 'overlay' $null; M 'UpdateGlow' @([datetime]'2026-06-01 12:00:00', [double]33)
Check '白天 nightAlpha=0 时 UpdateGlow 早退保持隐藏' ((F 'nightAlpha') -eq 0 -and (F 'nightGlow').Visibility -eq [System.Windows.Visibility]::Collapsed) ''

"7) [v1.8.0 Batch B] 边界 Bug 修复（截断/Watcher自愈/通知锁定/单会话review/UTF-8/MCP/长任务/清理.old）"
# processingFile 被杀软锁定无法删除时截断为 0 字节，避免二次 PollEvents 重复入账
$procFile = Join-Path $Dir 'events.processing.jsonl'
$tsLock = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds
[IO.File]::WriteAllText($procFile, "{`"ts`":$tsLock,`"ev`":`"UserPromptSubmit`",`"sid`":`"S_LOCK`",`"cwd`":`"p`"}`n", (New-Object Text.UTF8Encoding $false))
$promptsBefore = $st.Prompts; $xpBefore = $st.Xp
$lockStream = New-Object IO.FileStream($procFile, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
try {
  M 'PollEvents' $null
  $lenAfter = (Get-Item $procFile).Length
  M 'PollEvents' $null
  Check 'processingFile 删除被锁时截断为 0 字节且不重复入账' ($lenAfter -eq 0 -and $st.Prompts -eq ($promptsBefore + 1) -and $st.Xp -gt $xpBefore) "len=$lenAfter prompts=$($st.Prompts - $promptsBefore)"
} finally {
  $lockStream.Dispose()
  if (Test-Path $procFile) { Remove-Item $procFile -Force -ErrorAction SilentlyContinue }
}

# FileSystemWatcher.Error 自愈重建
$oldWatcher = F 'eventsWatcher'
SetF 'lastWatcherRestartUtc' ([long]0)
[IO.ErrorEventArgs]$simErr = New-Object IO.ErrorEventArgs ([Exception](New-Object Exception 'sim'))
$pw.GetMethod('OnEventWatcherError', $InstFlags).Invoke($w, [object[]]@($oldWatcher, $simErr))
$swW = [Diagnostics.Stopwatch]::StartNew()
while ([object]::ReferenceEquals((F 'eventsWatcher'), $oldWatcher) -and $swW.ElapsedMilliseconds -lt 2000) {
  $frame = New-Object System.Windows.Threading.DispatcherFrame
  [void]$w.Dispatcher.BeginInvoke([System.Windows.Threading.DispatcherPriority]::Background, [Action]{ $frame.Continue = $false })
  [System.Windows.Threading.Dispatcher]::PushFrame($frame)
  Start-Sleep -Milliseconds 10
}
Check 'FileSystemWatcher.Error 触发异步安全重建' ($null -ne (F 'eventsWatcher') -and -not [object]::ReferenceEquals((F 'eventsWatcher'), $oldWatcher) -and (F 'eventsWatcher').EnableRaisingEvents) ''

# 通知点击锁定来源会话
$sOther = [Activator]::CreateInstance($sessT, $true)
$sOther.State = 'waiting'; $sOther.App = 'claude'; $sOther.Project = 'other-proj'; $sOther.Last = [datetime]::Now
$sSrc = [Activator]::CreateInstance($sessT, $true)
$sSrc.State = 'review'; $sSrc.App = 'antigravity'; $sSrc.Project = 'agy-proj'; $sSrc.Last = [datetime]::Now.AddMinutes(-1)
$sessMap.Clear(); $sessMap['OTHER'] = $sOther; $sessMap['SRC'] = $sSrc
$cfg.SystemNotify = $true
$w.Hide()
SetF 'lastNotifyTitle' ''; SetF 'lastNotify' ([datetime]::MinValue)
M 'Notify' @('批量测试通知', '完成', $sSrc)
$w.Show()
$cfg.SystemNotify = $false
$ntArgs = [object[]]@([string]'', [string]'')
M 'ResolveNotifyTarget' $ntArgs
Check 'Notify 记录 lastNotifyApp/Project 且点击优先锁定来源会话' ((F 'lastNotifyApp') -eq 'antigravity' -and (F 'lastNotifyProject') -eq 'agy-proj' -and $ntArgs[0] -eq 'antigravity' -and $ntArgs[1] -eq 'agy-proj') "$($ntArgs[0])/$($ntArgs[1])"
SetF 'lastNotifyApp' ''; SetF 'lastNotifyProject' ''
$ntFallback = [object[]]@([string]'', [string]'')
M 'ResolveNotifyTarget' $ntFallback
Check 'lastNotify 为空时回退 TargetSession(null)' ($ntFallback[0] -eq 'claude' -and $ntFallback[1] -eq 'other-proj') "$($ntFallback[0])/$($ntFallback[1])"

# 多个待验收目标需要用户在会话一览里选择，只有成功聚焦的当前行才能消除 review。
$sRevNew = [Activator]::CreateInstance($sessT, $true)
$sRevNew.State = 'review'; $sRevNew.App = 'codex'; $sRevNew.Project = 'no-such-window-1'; $sRevNew.Last = [datetime]::Now
$sRevOld = [Activator]::CreateInstance($sessT, $true)
$sRevOld.State = 'review'; $sRevOld.App = 'codex'; $sRevOld.Project = 'no-such-window-2'; $sRevOld.Last = [datetime]::Now.AddMinutes(-2)
$sessMap.Clear(); $sessMap['R_NEW'] = $sRevNew; $sessMap['R_OLD'] = $sRevOld
M 'OnClick' $null
$picker = F 'sessionsWin'
Check 'OnClick 打开会话一览并保留两个 review' ($picker.IsVisible -and $sRevNew.State -eq 'review' -and $sRevOld.State -eq 'review') "new=$($sRevNew.State) old=$($sRevOld.State)"
if ($picker) { $picker.Close() }
$reviewRow = $pw.GetMethod('SessionRows', $InstFlags).Invoke($w, $null)[0]
M 'SessionFocused' @(,$reviewRow)
Check '聚焦成功回调仅清除所选 review' ($reviewRow[6] -eq 'R_NEW' -and $sRevNew.State -eq 'idle' -and $sRevOld.State -eq 'review') "new=$($sRevNew.State) old=$($sRevOld.State)"

# lines.txt 无 BOM UTF-8 正确读取中文
$linesPath = Join-Path $Dir 'lines.txt'
[IO.File]::WriteAllText($linesPath, "[摸头]`n无BOM中文台词测试`n", (New-Object Text.UTF8Encoding $false))
SetF 'linesStamp' ([datetime]::MinValue); SetF 'linesCheck' ([datetime]::MinValue)
M 'CheckLines' $null
$loadedLines = F 'myLines'
Check 'lines.txt 按显式 UTF-8 读取无 BOM 中文台词' ($loadedLines.ContainsKey('摸头') -and $loadedLines['摸头'][0] -eq '无BOM中文台词测试') ''

# 启动清理残留 .old
$appSub = Join-Path $Dir 'app'
[void](New-Item -ItemType Directory -Force $appSub)
$oldBin = Join-Path $appSub 'FireflyPet.exe.12345.old'
$legacyBin = Join-Path $appSub ('FireflyPet-' + [guid]::NewGuid().ToString('N') + '.old')
$lockedBin = Join-Path $appSub 'FireflyPet.exe.v1.11.2.old'
$untouched = @(
  (Join-Path $appSub 'unrelated.old'), (Join-Path $appSub 'FireflyPet.exe.123.older'),
  (Join-Path $appSub 'FireflyPet-settings.json.old'), (Join-Path $appSub 'FireflyPet.exe.config.old'),
  (Join-Path $appSub 'FireflyPet.exe.v1.2beta.old'), (Join-Path $appSub 'FireflyPet-0123456789abcdef0123456789abcdeg.old'),
  (Join-Path $appSub ('FireflyPet-' + [guid]::NewGuid().ToString('D') + '.old')),
  (Join-Path $Dir 'FireflyPet.exe.123.old')
)
foreach ($file in $untouched + @($legacyBin, $lockedBin)) { [IO.File]::WriteAllText($file, 'old') }
[IO.File]::WriteAllText($oldBin, 'old')
$cleanup = $prog.GetMethod('CleanOldBinaries', $StaticFlags)
$oldLock = [IO.File]::OpenRead($lockedBin)
try {
  $cleanup.Invoke($null, $null)
  Check 'CleanOldBinaries 清理两代 .old 并跳过被占用文件' (-not (Test-Path $oldBin) -and -not (Test-Path $legacyBin) -and (Test-Path $lockedBin)) ''
} finally { $oldLock.Dispose() }
$cleanup.Invoke($null, $null)
Check '解锁后清理版本备份，保留设置、非标准文件名和 app 外文件' (-not (Test-Path $lockedBin) -and @($untouched | Where-Object { -not (Test-Path $_) }).Count -eq 0) ''

# ToolText MCP 工具 detail 保留
$toolText = $pw.GetMethod('ToolText', $StaticFlags)
$ttExec = $toolText.Invoke($null, @('mcp__agy-model-router__codex_router_exec', '修 bug'))
$ttRev = $toolText.Invoke($null, @('mcp__router__codex_router_review', '审 PR'))
$ttRes = $toolText.Invoke($null, @('mcp__router__codex_router_resume', '继续任务'))
$ttVl = $toolText.Invoke($null, @('mcp__router__vl_read_image', 'ui.png'))
$ttOther = $toolText.Invoke($null, @('mcp__custom__query_db', 'users'))
$ttEmpty = $toolText.Invoke($null, @('mcp__custom__ping', ''))
Check 'ToolText 拆包 MCP 工具并保留 detail' ($ttExec -eq '请 Codex 编码：修 bug' -and $ttRev -eq '请 Codex 审查：审 PR' -and $ttRes -eq '继续 Codex：继续任务' -and $ttVl -eq '看图：ui.png' -and $ttOther -eq '调用 query_db：users' -and $ttEmpty -eq '调用 ping') "$ttExec|$ttRev|$ttRes|$ttVl|$ttOther|$ttEmpty"

# elicitation_dialog 触发 waving 招手，且同会话后续工具事件温和收起 bubbleSticky
$sessMap.Clear()
SetF 'overlay' $null; $pw.GetField('overlays', $BF).GetValue($w).Clear(); SetF 'bubbleSticky' $false; SetF 'stickySid' ''
$applyM = $pw.GetMethod('Apply', $InstFlags)
$nowTs = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds
$dElic = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dElic['ev'] = 'Notification'; $dElic['ntype'] = 'elicitation_dialog'; $dElic['sid'] = 'S_ASK'; $dElic['cwd'] = 'proj'; $dElic['msg'] = '请选择方案'; $dElic['ts'] = $nowTs
$applyM.Invoke($w, @($dElic.PSObject.BaseObject, $nowTs, $true))
$ov = F 'overlay'
Check 'elicitation_dialog 触发 waving 招手并置 bubbleSticky' ($null -ne $ov -and $ov.Key -eq 'waving' -and (F 'bubbleSticky') -eq $true) ''
$dPost = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dPost['ev'] = 'PostToolUse'; $dPost['sid'] = 'S_ASK'; $dPost['tool'] = 'ask_question'; $dPost['ts'] = $nowTs + 10
$applyM.Invoke($w, @($dPost.PSObject.BaseObject, ($nowTs + 10), $true))
Check '同会话后续 PostToolUse 自动收起 bubbleSticky' ((F 'bubbleSticky') -eq $false -and $sessMap['S_ASK'].State -eq 'running') ''

# 长耗时任务放宽 StuckMinutes 至 max(stuck*3, 30) 且不提前清零 Subagents
$cfg.StuckMinutes = 5
$sSub = [Activator]::CreateInstance($sessT, $true)
$sSub.State = 'running'; $sSub.Subagents = 2; $sSub.Last = [datetime]::Now.AddMinutes(-15); $sSub.StuckWarned = $false
$sCodexTool = [Activator]::CreateInstance($sessT, $true)
$sCodexTool.State = 'running'; $sCodexTool.LastTool = 'mcp__agy__codex_router_exec'; $sCodexTool.Last = [datetime]::Now.AddMinutes(-20); $sCodexTool.StuckWarned = $false
$sessMap.Clear(); $sessMap['SUB'] = $sSub; $sessMap['LONG'] = $sCodexTool
M 'CheckStale' @([datetime]::Now)
Check '子代理运行 15 分钟不清零且不误报卡住' ($sSub.Subagents -eq 2 -and -not $sSub.StuckWarned) "sub=$($sSub.Subagents) warn=$($sSub.StuckWarned)"
Check '长耗时工具 codex_router_exec 20 分钟不误报卡住' (-not $sCodexTool.StuckWarned) ''
$sCodexTool.Last = [datetime]::Now.AddMinutes(-31)
M 'CheckStale' @([datetime]::Now)
Check '长耗时工具超 30 分钟触发温和提醒文案' ($sCodexTool.StuckWarned -and (Bubble) -like '*后台任务跑了挺久，要去看一眼吗？*') (Bubble)

"8) [v1.8.0 Batch B] 多端生命周期守护与菜单文案"
$watchT = $asm.GetType('FireflyPet.Watcher')
$anyHostM = $watchT.GetMethod('AnyHostDesktopRunning', $StaticFlags)
$isHostM = $watchT.GetMethod('IsHostDesktopPath', $StaticFlags)
$swHost = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt 50; $i++) { $null = $anyHostM.Invoke($null, $null) }
$hostMs = $swHost.Elapsed.TotalMilliseconds / 50
Check ("Watcher.AnyHostDesktopRunning 存在且轻量（均耗 {0:N2}ms）" -f $hostMs) ($null -ne $anyHostM -and $hostMs -lt 15) ''
$hostOk = $isHostM.Invoke($null, @('C:\Users\u\AppData\Local\AnthropicClaude\claude.exe')) `
  -and $isHostM.Invoke($null, @('C:\Users\u\AppData\Local\Programs\Antigravity\Antigravity.exe')) `
  -and $isHostM.Invoke($null, @('C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64__abc\app\Codex.exe')) `
  -and (-not $isHostM.Invoke($null, @('C:\Users\u\AppData\Roaming\npm\node_modules\@openai\codex\vendor\codex.exe'))) `
  -and (-not $isHostM.Invoke($null, @('C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64__abc\app\resources\codex.exe'))) `
  -and (-not $isHostM.Invoke($null, @('C:\Users\u\.local\bin\claude.exe')))
Check 'IsHostDesktopPath 精准识别三端桌面程序并排除 CLI' $hostOk ''
Check 'HasActiveSession 在存在 running 会话时暂缓退出' ((M 'HasActiveSession' $null) -eq $true) ''
$sessMap.Clear()
Check 'HasActiveSession 在无活跃会话时允许跟随退出' ((M 'HasActiveSession' $null) -eq $false) ''
$allHeaders = @((Collect-MenuItems (M 'BuildMenu' $null).Items) | ForEach-Object { [string]$_.Header })
Check '右键菜单已更新为多端跟随文案' (($allHeaders -contains '跟随桌面端出现 / 退出') -and ($allHeaders -contains '开机自启（打开 AI 桌面端时自动出现）')) ''
Check 'Config.FollowClaude 字段名向后兼容' ($null -ne $cfgT.GetField('FollowClaude', $InstFlags) -or $null -ne $cfgT.GetProperty('FollowClaude', $InstFlags)) ''

"9) 安全审计回归（UNC/设备路径、notepad消毒、只读锁偏移、Watcher校验、CheckStale/LastTool、CtxSeq、空闲降频、AGY路径）"
$uncArgs = [object[]]@('\\server\share\a.jsonl', [long]0, [string]'', [long]0)
$devArgs = [object[]]@('\\.\NUL', [long]0, [string]'', [long]0)
Check 'TryReadContextUsageEx 拒绝 UNC 与设备路径' ((-not $tryReadEx.Invoke($null, $uncArgs)) -and (-not $tryReadEx.Invoke($null, $devArgs))) ''
$normAuditOk = ($normPath.Invoke($null, @('\\?\GlobalRoot\Device\HarddiskVolume1\a.jsonl')) -eq '') `
  -and ($normPath.Invoke($null, @('\\?\globalroot\x')) -eq '') `
  -and ($normPath.Invoke($null, @('\\?\Volume{12345678-1234-1234-1234-1234567890ab}\a.jsonl')) -eq '') `
  -and ($normPath.Invoke($null, @('\\.\NUL')) -eq '') `
  -and ($normPath.Invoke($null, @('//./NUL')) -eq '') `
  -and ($normPath.Invoke($null, @('\\?\UNC\')) -eq '') `
  -and ($normPath.Invoke($null, @('//?/unc///')) -eq '') `
  -and ($normPath.Invoke($null, @('\\?\')) -eq '') `
  -and ($normPath.Invoke($null, @('//?/')) -eq '')
Check 'NormalizeWinPath 拒绝 GlobalRoot/Volume/设备路径与空扩展前缀' $normAuditOk ''

function RawArr([object[]]$items) {
  $r = New-Object object[] $items.Length
  for ($k = 0; $k -lt $items.Length; $k++) { $r[$k] = if ($null -ne $items[$k]) { $items[$k].PSObject.BaseObject } else { $null } }
  return ,$r
}
$sanNote = $pw.GetMethod('TrySanitizeNotepadPath', $StaticFlags)
$nBad1 = RawArr @('C:\tmp\a"b.json', '配置', '')
$nBad2 = RawArr @("C:\tmp\a`nb.json", '配置', '')
$nBad3 = RawArr @("C:\tmp\a`0b.json", '配置', '')
$nOk = RawArr @((Join-Path $Dir 'config.json'), '配置', '')
Check 'TrySanitizeNotepadPath 拒绝引号/换行/NUL 并接受正常路径' ((-not $sanNote.Invoke($null, $nBad1)) -and (-not $sanNote.Invoke($null, $nBad2)) -and (-not $sanNote.Invoke($null, $nBad3)) -and $sanNote.Invoke($null, $nOk)) ''

# 只读共享锁（既不可删除也不可截断）下依赖消费偏移防重复入账
$roFile = Join-Path $Dir 'events.processing.jsonl'
$tsRo = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds
[IO.File]::WriteAllText($roFile, "{`"ts`":$tsRo,`"ev`":`"UserPromptSubmit`",`"sid`":`"S_RO`",`"cwd`":`"p`"}`n", (New-Object Text.UTF8Encoding $false))
$pBeforeRo = $st.Prompts
$roStream = New-Object IO.FileStream($roFile, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
  M 'PollEvents' $null
  M 'PollEvents' $null
  Check 'processingFile 只读共享锁无法截断时不重复入账' ($st.Prompts -eq ($pBeforeRo + 1) -and [long](F 'processingConsumedOffset') -gt 0) "delta=$($st.Prompts - $pBeforeRo) off=$(F 'processingConsumedOffset')"
} finally {
  $roStream.Dispose()
  M 'PollEvents' $null
}
Check '释放只读共享锁后清理 processingFile 并归零偏移' ((-not (Test-Path $roFile)) -and [long](F 'processingConsumedOffset') -eq 0) ''

# 旧 FileSystemWatcher 实例的 Error 回调被忽略
$curW = F 'eventsWatcher'
$fakeW = New-Object IO.FileSystemWatcher($Dir)
try {
  SetF 'lastWatcherRestartUtc' ([long]0)
  $pw.GetMethod('OnEventWatcherError', $InstFlags).Invoke($w, [object[]]@($fakeW, $simErr))
  Start-Sleep -Milliseconds 60
  Check 'OnEventWatcherError 忽略非当前 eventsWatcher 的旧 sender' ([object]::ReferenceEquals((F 'eventsWatcher'), $curW)) ''
} finally {
  $fakeW.Dispose()
}

# PostToolUse / PostToolUseFailure 清空 LastTool，CheckStale 长任务硬重置阈值 = max(60, longStuckMin + 5)
$sessMap.Clear()
$tsTool = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds
$dPre = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dPre['ev'] = 'PreToolUse'; $dPre['sid'] = 'S_LT'; $dPre['tool'] = 'mcp__r__codex_router_exec'; $dPre['ts'] = $tsTool
$applyM.Invoke($w, @($dPre.PSObject.BaseObject, $tsTool, $false)) | Out-Null
$afterPre = $sessMap['S_LT'].LastTool
$dPostClr = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dPostClr['ev'] = 'PostToolUse'; $dPostClr['sid'] = 'S_LT'; $dPostClr['tool'] = 'mcp__r__codex_router_exec'; $dPostClr['ts'] = $tsTool + 10
$applyM.Invoke($w, @($dPostClr.PSObject.BaseObject, ($tsTool + 10), $false)) | Out-Null
$afterPost = $sessMap['S_LT'].LastTool
$applyM.Invoke($w, @($dPre.PSObject.BaseObject, ($tsTool + 20), $false)) | Out-Null
$dFailClr = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dFailClr['ev'] = 'PostToolUseFailure'; $dFailClr['sid'] = 'S_LT'; $dFailClr['tool'] = 'mcp__r__codex_router_exec'; $dFailClr['ts'] = $tsTool + 30
$applyM.Invoke($w, @($dFailClr.PSObject.BaseObject, ($tsTool + 30), $false)) | Out-Null
Check 'PreToolUse 写入 LastTool，PostToolUse / PostToolUseFailure 清空 LastTool' ($afterPre -eq 'mcp__r__codex_router_exec' -and $null -eq $afterPost -and $null -eq $sessMap['S_LT'].LastTool) "pre=$afterPre post=$afterPost fail=$($sessMap['S_LT'].LastTool)"

$cfg.StuckMinutes = 30 # longStuckMin=90, hardRunningMin=95
$sLong70 = [Activator]::CreateInstance($sessT, $true)
$sLong70.State = 'running'; $sLong70.Last = [datetime]::Now.AddMinutes(-70); $sLong70.LastTool = 'Agent'
$sLong96 = [Activator]::CreateInstance($sessT, $true)
$sLong96.State = 'running'; $sLong96.Last = [datetime]::Now.AddMinutes(-96); $sLong96.LastTool = 'Agent'
$sessMap.Clear(); $sessMap['L70'] = $sLong70; $sessMap['L96'] = $sLong96
M 'CheckStale' @([datetime]::Now)
Check 'CheckStale 运行硬重置阈值遵循 max(60, longStuckMin+5)' ($sLong70.State -eq 'running' -and $sLong96.State -eq 'idle') "70=$($sLong70.State) 96=$($sLong96.State)"

# Stop 等待态弹 sticky 气泡且 PostToolUseFailure/SubagentStart/StopFailure/SessionEnd 正确释放
$sessMap.Clear()
$tsW = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds
$dStopWait = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dStopWait['ev'] = 'Stop'; $dStopWait['sid'] = 'S_SW'; $dStopWait['ntype'] = 'permission_prompt'; $dStopWait['ts'] = $tsW
$applyM.Invoke($w, @($dStopWait.PSObject.BaseObject, $tsW, $true)) | Out-Null
$swSticky = (F 'bubbleSticky') -and ((F 'stickySid') -eq 'S_SW') -and ((Bubble) -notlike '*完成啦*')
$dEnd = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dEnd['ev'] = 'SessionEnd'; $dEnd['sid'] = 'S_SW'; $dEnd['ts'] = $tsW + 10
$applyM.Invoke($w, @($dEnd.PSObject.BaseObject, ($tsW + 10), $false)) | Out-Null
$swCleared = (-not (F 'bubbleSticky')) -and ((F 'stickySid') -eq '')
$dStopWait2 = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dStopWait2['ev'] = 'Stop'; $dStopWait2['sid'] = 'S_SW2'; $dStopWait2['ntype'] = 'elicitation_dialog'; $dStopWait2['ts'] = $tsW + 20
$applyM.Invoke($w, @($dStopWait2.PSObject.BaseObject, ($tsW + 20), $true)) | Out-Null
$dSub = New-Object 'System.Collections.Generic.Dictionary[string,object]'
$dSub['ev'] = 'SubagentStart'; $dSub['sid'] = 'S_SW2'; $dSub['ts'] = $tsW + 30
$applyM.Invoke($w, @($dSub.PSObject.BaseObject, ($tsW + 30), $true)) | Out-Null
Check 'Stop 等待态置 sticky 气泡，SessionEnd/SubagentStart 释放等待气泡' ($swSticky -and $swCleared -and (-not (F 'bubbleSticky'))) "st=$swSticky clr=$swCleared sub=$(F 'bubbleSticky')"

# ApplyCtxResult 拒收过期 CtxSeq 或已移除会话
$sSeq = [Activator]::CreateInstance($sessT, $true)
$sSeq.CtxGen = 1; $sSeq.CtxSeq = 5
$sessMap.Clear(); $sessMap['SEQ'] = $sSeq
$applyCtxM = $pw.GetMethod('ApplyCtxResult', $InstFlags)
$applyCtxM.Invoke($w, @($sSeq, [int]1, [int]4, [long]50000, [long]200000, $false)) | Out-Null
$staleSeqIgnored = ($sSeq.CtxTokens -eq 0)
$sessMap.Clear()
$applyCtxM.Invoke($w, @($sSeq, [int]1, [int]5, [long]50000, [long]200000, $false)) | Out-Null
Check 'ApplyCtxResult 校验 CtxSeq 与会话存活' ($staleSeqIgnored -and $sSeq.CtxTokens -eq 0) "tok=$($sSeq.CtxTokens)"

# 夜间 Lv.20 与静止停靠 >500ms 允许进入 120ms 低频档
$sessMap.Clear()
SetF 'curAnim' 'idle'; SetF 'overlay' $null; $pw.GetField('overlays', $BF).GetValue($w).Clear()
SetF 'walking' $false; SetF 'throwing' $false; SetF 'dragging' $false; SetF 'pressed' $false
SetF 'perchReturning' $false; SetF 'ballOn' $false; SetF 'gameOn' $false
$pw.GetField('sparks', $BF).GetValue($w).Clear(); $pw.GetField('orbiters', $BF).GetValue($w).Clear(); SetF 'squashOn' $false
SetF 'looking' $false; SetF 'lookIdx' ([int]-1)
SetF 'bubbleSticky' $false; SetF 'bubbleUntil' ([datetime]::MinValue); SetF 'bubbleAlpha' ([double]0); SetF 'bubbleHover' $false; M 'ClearBubbleQueue' $null
SetF 'curLevel' ([int]25); SetF 'nightAlpha' ([double]0.6); SetF 'perched' $true
$clkNow = (F 'clock').Elapsed.TotalMilliseconds
SetF 'lastPerchMoveMs' ($clkNow - 600)
M 'UpdateTickInterval' @([datetime]'2026-06-01 22:00:00', [double]5, 'idle')
$slowNightPerch = ($tickTimer.Interval.TotalMilliseconds -eq 120)
SetF 'lastPerchMoveMs' ($clkNow)
M 'UpdateTickInterval' @([datetime]'2026-06-01 22:00:00', [double]5, 'idle')
Check '夜间 Lv.20 且停靠静止 >500ms 降帧 120ms，刚移动维持 33ms' ($slowNightPerch -and $tickTimer.Interval.TotalMilliseconds -eq 33) "slow=$slowNightPerch cur=$($tickTimer.Interval.TotalMilliseconds)"
SetF 'perched' $false

# IsAntigravityDesktopPath 排除 node_modules 与 npm
$isAgyM = $watchT.GetMethod('IsAntigravityDesktopPath', $StaticFlags)
Check 'IsAntigravityDesktopPath 排除 node_modules 与 npm 路径' ((-not $isAgyM.Invoke($null, @('C:\repo\node_modules\pkg\Antigravity.exe'))) -and (-not $isAgyM.Invoke($null, @('C:\Users\u\AppData\Roaming\npm\antigravity.exe')))) ''

# SetBubbleAlpha(0) 重置 bubbleHover
SetF 'bubbleHover' $true; SetF 'bubbleRemainMs' ([double]1200)
M 'SetBubbleAlpha' @([double]0)
Check 'SetBubbleAlpha(0) 同步清除 bubbleHover 与 bubbleRemainMs' ((-not (F 'bubbleHover')) -and [double](F 'bubbleRemainMs') -eq 0) ''

$w.Close()
Check '窗口关闭后 FileSystemWatcher 已释放置空' ($null -eq (F 'eventsWatcher')) ''
Remove-Item -Recurse -Force $Dir -ErrorAction SilentlyContinue

if ($fail -eq 0) { "全部通过" } else { "$fail 项失败"; exit 1 }
