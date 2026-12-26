# v1.6.0：自定义台词、连戳躲开、上下文快满提醒、扔光球、接萤火小游戏

# 用法：powershell -NoProfile -STA -File tests\t_play.ps1 [-Exe plugins\firefly-pet\bin\FireflyPet.exe]

# 会在屏幕上短暂显示一只测试用的流萤和几颗光球（临时数据目录，不碰真实数据），结束后关闭

param([string]$Exe = "$PSScriptRoot\..\plugins\firefly-pet\bin\FireflyPet.exe", [string]$Dir = "$env:TEMP\ff-t-play")

[Console]::OutputEncoding = [Text.Encoding]::UTF8

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName PresentationFramework

$Exe = (Resolve-Path $Exe).Path

if (Test-Path $Dir) { Remove-Item -Recurse -Force $Dir }

New-Item -ItemType Directory $Dir | Out-Null

$t = (Get-Date).ToString('yyyy-MM-dd')

[IO.File]::WriteAllText("$Dir\stats.json", "{`"Xp`":100,`"Completes`":5,`"FirstMet`":`"2026-10-01`",`"Today`":`"$t`",`"History`":[]}")

[IO.File]::WriteAllText("$Dir\config.json", '{"AutoStart":false,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"HideInFullscreen":false,"BreakReminder":false,"Festive":false}')

$asm = [Reflection.Assembly]::LoadFrom($Exe)

$S = [Reflection.BindingFlags]'Public,NonPublic,Static'; $BF = [Reflection.BindingFlags]'Public,NonPublic,Instance'

$prog = $asm.GetType('FireflyPet.Program')

$prog.GetField('DataDir', $S).SetValue($null, $Dir)

$prog.GetField('AppDir', $S).SetValue($null, [IO.Path]::GetDirectoryName($Exe) + '\')

$fail = 0

function Check($name, $ok, $info) { if ($ok) { "  ok   $name" } else { "  FAIL $name  $info"; $script:fail++ } }

$pw = $asm.GetType('FireflyPet.PetWindow')



"1) 台词文件解析"

$parse = $pw.GetMethod('ParseLines', $S)

$d = $parse.Invoke($null, @(, [string[]]@('# 注释', '[摸头]', '  你好呀  ', '', '# 也是注释', '[完成]', '搞定！', '[摸头]', '再来', '[空]', ('长' * 100), '没有分组的行不会丢错')))

Check '摸头两句（同名分组合并、去掉首尾空白）' ($d['摸头'].Count -eq 2 -and $d['摸头'][0] -eq '你好呀' -and $d['摸头'][1] -eq '再来') ($d['摸头'] -join '|')

Check '完成一句' ($d['完成'].Count -eq 1) ''

Check '超长台词截到 80 字' ($d['空'][0].Length -eq 80) ''



"2) 上下文用量"

$ctx = $pw.GetMethod('ContextTokens', $S)

$pct = $pw.GetMethod('CtxPercent', $S)

$tp = "$Dir\session.jsonl"

$u = '{"type":"user","message":{"role":"user","content":"hi \"usage\":{\"input_tokens\":999999}"}}'

$a1 = '{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"x"}],"usage":{"input_tokens":3,"cache_creation_input_tokens":1000,"cache_read_input_tokens":40000,"output_tokens":500,"cache_creation":{"ephemeral_5m_input_tokens":1000}}}}'

$side = '{"isSidechain":true,"type":"assistant","message":{"usage":{"input_tokens":5,"cache_read_input_tokens":190000,"output_tokens":1}}}'

$big = '{"type":"user","message":{"content":"' + ('a' * 700000) + '"}}'

[IO.File]::WriteAllText($tp, ($u, $a1, $side, $u) -join "`n")

Check '只取最后一条主线回复，不算子代理、不认聊天内容里的假 usage' (($ctx.Invoke($null, @($tp))) -eq 41503) ($ctx.Invoke($null, @($tp)))

[IO.File]::WriteAllText($tp, ($a1, $big, $a1.Replace('40000', '150000'), $big) -join "`n")

Check '末尾有超长行时只读最后 512KB 也能找到' (($ctx.Invoke($null, @($tp))) -eq 0) '（最后 512KB 里没有回复，应读不到）'

[IO.File]::WriteAllText($tp, ($a1, $big, $a1.Replace('40000', '150000')) -join "`n")

Check '截断后的最后一条回复' (($ctx.Invoke($null, @($tp))) -eq 151503) ($ctx.Invoke($null, @($tp)))

Check '文件不存在返回 0' (($ctx.Invoke($null, @("$Dir\none.jsonl"))) -eq 0) ''

Check '百分比：100K/200K=50%，250K 按 1M 算=25%' (($pct.Invoke($null, @([long]100000))) -eq 50 -and ($pct.Invoke($null, @([long]250000))) -eq 25) ''

$sample = [IO.Path]::Combine($Dir, 'claude-main.jsonl')
$reply = '{"type":"assistant","isSidechain":false,"message":{"role":"assistant","model":"claude-sonnet-4-5","content":[{"type":"text","text":"完成"}],"usage":{"input_tokens":12,"cache_creation_input_tokens":64,"cache_read_input_tokens":1024,"output_tokens":20}}}'
[IO.File]::WriteAllLines($sample, [string[]]@($a1, $u, $reply, $side, '{"type":"summary","summary":"done"}'))
$n = $ctx.Invoke($null, [object[]]@([string]$sample))
Check '临时 Claude 记录取最新主线完整用量，忽略子代理和摘要' ($n -eq 1120) $n



"3) 桌宠"

$w = [Activator]::CreateInstance($pw, $BF, $null, @($false), $null)

$w.Show()

function F($n) { $pw.GetField($n, $BF).GetValue($w) }

function SetF($n, $v) { $pw.GetField($n, $BF).SetValue($w, $v) }

function M($n, [object[]]$a) {
  # PowerShell 5.1 反射调用需逐项解包，按下标赋值保留数组参数和空值。
  $raw = $null
  if ($null -ne $a) {
    $raw = [object[]]::new($a.Length)
    for ($idx = 0; $idx -lt $a.Length; $idx++) {
      if ($null -ne $a[$idx]) { $raw[$idx] = $a[$idx].PSObject.BaseObject }
    }
  }
  $pw.GetMethod($n, $BF).Invoke($w, $raw)
}

function Bubble { (F 'bubbleText').Text }

$st = F 'stats'; $cfg = F 'cfg'

function Ev($ev, $extra) {

  $e = New-Object 'System.Collections.Generic.Dictionary[string,object]'

  $ms = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds

  $e['ev'] = $ev; $e['sid'] = 'S1'; $e['cwd'] = 'demo'; $e['ts'] = $ms

  foreach ($k in $extra.Keys) { $e[$k] = $extra[$k] }

  M 'Apply' @($e, $ms, $true)

}



"  3a) 自定义台词生效"

[IO.File]::WriteAllText("$Dir\lines.txt", "[摸头]`r`n专属台词ABC`r`n", (New-Object Text.UTF8Encoding $true))

SetF 'linesCheck' ([datetime]::MinValue); M 'CheckLines' $null

$hit = 0; for ($i = 0; $i -lt 40; $i++) { if ((M 'MyLine' @('摸头', '默认')) -eq '专属台词ABC') { $hit++ } }

Check ("一半左右用你写的（40 次里 {0} 次）" -f $hit) ($hit -gt 8 -and $hit -lt 32) ''

Check '没写的分组用自带的' ((M 'MyLine' @('连戳', '默认')) -eq '默认') ''



"  3b) 连戳躲开"

$st.TodayPats = 15

for ($i = 0; $i -lt 5; $i++) { M 'OnClick' $null }

Check '摸头还加经验时：连点 5 下也不躲，经验照加' ((-not (F 'dodging')) -and $st.TodayPats -eq 20) $st.TodayPats

$x0 = $w.Left

for ($i = 0; $i -lt 4; $i++) { M 'OnClick' $null }

Check '经验拿满后：点 4 下还不躲' (-not (F 'dodging')) ''

M 'OnClick' $null

Check '第 5 下：嘟囔一句并跑开' ((F 'dodging') -and (F 'walking') -and [math]::Abs((F 'walkTarget') - $x0) -ge 60) (Bubble)

$pokeText = Bubble; $pats0 = $st.Pats

for ($i = 0; $i -lt 6; $i++) { M 'OnClick' $null }

Check '跑开途中继续快速点：气泡不被覆盖，也不算摸头' (((Bubble) -eq $pokeText) -and $st.Pats -eq $pats0 -and (F 'dodging')) (Bubble)

for ($i = 0; $i -lt 200 -and (F 'walking'); $i++) { M 'UpdateWander' @([datetime]::Now, [double]33, 'idle') }

Check '跑到了，停下' ((-not (F 'walking')) -and (-not (F 'dodging')) -and [math]::Abs($w.Left - (F 'walkTarget')) -lt 1) $w.Left

M 'OnClick' $null

Check '刚跑到、气泡还在：点击仍然不理' (((Bubble) -eq $pokeText) -and $st.Pats -eq $pats0) (Bubble)

SetF 'pokeQuietUntil' ([datetime]::MinValue)

M 'OnClick' $null

Check '气泡过后再点：正常摸头，重新计数' ((-not (F 'dodging')) -and $st.Pats -eq $pats0 + 1) $st.Pats



"  3c) 上下文快满提醒"

[IO.File]::WriteAllText($tp, $a1.Replace('40000', '60000'))

Ev 'SessionStart' @{ source = 'startup'; tp = $tp }

Ev 'UserPromptSubmit' @{}

Ev 'Stop' @{}

Check '脚下不再有体力条' ($null -eq $pw.GetField('ctxChip', $BF)) ''

Check '会话一览标上下文 30%（已用 61503/200K）' ($pw.GetMethod('SessionRows', $BF).Invoke($w, $null)[0][1] -like '*上下文 30%*') ''

[IO.File]::WriteAllText($tp, $a1.Replace('40000', '170000'))

Ev 'UserPromptSubmit' @{}; Ev 'Stop' @{}

Check '用到 85%：排队提醒' ($null -ne (F 'ctxWarnSession')) ''

function Expire-PlayBubble {
  SetF 'bubbleSticky' $false; SetF 'bubbleHover' $false
  SetF 'bubbleUntil' ([datetime]::MinValue); M 'ClearBubbleQueue' $null
}
# 模拟等待 6 秒，先让完成提示读完，再检查延迟的上下文提醒。
Expire-PlayBubble
$deliveredOwner = F 'ctxWarnSession'
SetF 'ctxWarnAt' ([datetime]::Now.AddSeconds(-1)); M 'CheckCtxWarn' $null

Check '完成气泡到期后显示 85% 提醒，标记已送达并清空定时' ((Bubble) -like '*上下文已经用了 85%*' -and $null -eq (F 'ctxWarnSession') -and (F 'ctxWarnAt') -eq [datetime]::MinValue -and $deliveredOwner.CtxWarned) (Bubble)

Ev 'UserPromptSubmit' @{}; Ev 'Stop' @{}

Check '同一会话不重复提醒' ($null -eq (F 'ctxWarnSession')) ''

Ev 'SessionStart' @{ source = 'compact'; tp = $tp }

Check '压缩后一览里先不标，等下次回复' ($pw.GetMethod('SessionRows', $BF).Invoke($w, $null)[0][1] -notlike '*上下文*') ''

$cfg.CtxBar = $false; Ev 'UserPromptSubmit' @{}; Ev 'Stop' @{}

Check '关掉提醒后用到 85% 也不提醒' ($null -eq (F 'ctxWarnSession')) ''

$cfg.CtxBar = $true

# R200-002 每个用例都先由真实结果排队，防止无提醒时误判通过。
$warnSessions = F 'sessions'
$warnOwner = $warnSessions['S1']
function Set-PlayWarning {
  M 'ApplyCtxResult' @($warnOwner, [int]$warnOwner.CtxGen, [int]$warnOwner.CtxSeq, [long]170000, [long]200000, $true)
  Check '未送达的告警可重新排队，绑定当前会话代次' (-not $warnOwner.CtxWarned -and (F 'ctxWarnSession') -eq $warnOwner -and (F 'ctxWarnGen') -eq $warnOwner.CtxGen -and (F 'ctxWarnAt') -gt [datetime]::Now) ''
}
foreach ($source in 'compact', 'clear', 'resume', 'startup') {
  Set-PlayWarning
  $oldSeq = [int]$warnOwner.CtxSeq
  $oldGen = [int]$warnOwner.CtxGen
  Ev 'SessionStart' @{ source = $source }
  M 'ApplyCtxResult' @($warnOwner, $oldGen, $oldSeq, [long]190000, [long]200000, $true)
  Check "$source 撤销旧告警并拒绝在途结果" ($warnOwner.CtxSeq -gt $oldSeq -and $warnOwner.CtxTokens -ne 190000 -and $null -eq (F 'ctxWarnSession') -and (F 'ctxWarnAt') -eq [datetime]::MinValue) ''
}
foreach ($reason in 'disabled', 'generation', 'empty', 'below80', 'removed') {
  Set-PlayWarning
  switch ($reason) {
    'disabled' { $cfg.CtxBar = $false }
    'generation' { $warnOwner.CtxGen++ }
    'empty' { $warnOwner.CtxTokens = 0 }
    'below80' { M 'ApplyCtxResult' @($warnOwner, [int]$warnOwner.CtxGen, [int]$warnOwner.CtxSeq, [long]150000, [long]200000, $true) }
    'removed' { [void]$warnSessions.Remove('S1') }
  }
  Expire-PlayBubble
  if ($null -ne (F 'ctxWarnSession')) { SetF 'ctxWarnAt' ([datetime]::Now.AddSeconds(-1)) }
  M 'CheckCtxWarn' $null
  Check "告警过期校验 $reason 静默撤销" ($null -eq (F 'ctxWarnSession') -and (F 'bubbleUntil') -eq [datetime]::MinValue -and $pw.GetField('bubbleQueue', $BF).GetValue($w).Count -eq 0) (Bubble)
  $cfg.CtxBar = $true; $warnSessions['S1'] = $warnOwner
}
Set-PlayWarning
Ev 'Stop' @{}
SetF 'ctxWarnAt' ([datetime]::Now.AddSeconds(-1)); M 'CheckCtxWarn' $null
Check '关键气泡未到期时告警仍绑定会话，可继续撤销' ((F 'ctxWarnSession') -eq $warnOwner -and (F 'activeTag').Status -eq '待验收') (Bubble)
Ev 'SessionEnd' @{}
Check '会话结束立即撤销告警' (-not $warnSessions.ContainsKey('S1') -and $null -eq (F 'ctxWarnSession') -and (F 'ctxWarnAt') -eq [datetime]::MinValue) ''

"  3d) 扔光球"

SetF 'overlay' $null

$xp0 = $st.Xp; $play0 = $st.TodayPlayXp

M 'ThrowBall' $null

$ball = F 'ball'

Check '扔出光球（单独的小窗口）' ((F 'ballOn') -and $ball.IsVisible) ''

$caught = $false

for ($i = 0; $i -lt 900; $i++) {

  M 'UpdateBall' @([double]33); M 'UpdateWander' @([datetime]::Now, [double]33, 'idle')

  if (-not (F 'ballOn')) { $caught = $true; break }

}

Check ("她追过去接住了（模拟 {0:N1} 秒）" -f ($i * 0.033)) ($caught -and $st.Balls -eq 1 -and -not $ball.IsVisible) ''

Check '接住 +1 经验' ($st.TodayPlayXp -eq $play0 + 1 -and $st.Xp -ge $xp0 + 1) $st.TodayPlayXp

M 'ThrowBall' $null

SetF 'ballAge' ([double]30000); M 'UpdateBall' @([double]1)

Check '25 秒没接到就收回' (-not (F 'ballOn')) ''



"  3e) 接萤火小游戏"

Expire-PlayBubble
Ev 'SessionStart' @{ source = 'startup' }; Ev 'UserPromptSubmit' @{}; Ev 'Stop' @{}
$doneUntil = F 'bubbleUntil'
$doneText = Bubble
Ev 'PreToolUse' @{ sid = 'other'; tool = 'Read'; detail = 'background.cs' }
Check '开局前 5 秒完成保护仍挡住后台工具动态' ((F 'activeTag').Status -eq '待验收' -and $doneUntil -gt [datetime]::Now -and (Bubble) -eq $doneText) (Bubble)
M 'StartGame' $null

Check '完成保护期内主动开局立即显示准备提示' ((F 'gameOn') -and (Bubble) -like '*接萤火*准备*') (Bubble)

SetF 'gameStart' ([double]((F 'clock').Elapsed.TotalMilliseconds - 1000)); SetF 'nextMote' ([double]1e12)
M 'UpdateGame' @([double]0)
Check '准备文案中的 bug 不阻挡第一秒计时' ((Bubble) -like '0 分 · 还剩 * 秒') (Bubble)
$firstSec = F 'lastGameSec'
SetF 'gameStart' ([double]((F 'gameStart') - 1000)); M 'UpdateGame' @([double]0)
Check '下一秒立即更新倒计时' ((F 'lastGameSec') -lt $firstSec -and (Bubble) -eq "0 分 · 还剩 $(F 'lastGameSec') 秒") (Bubble)

$motes = $pw.GetField('motes', $BF).GetValue($w)

function SpawnAt($bug) {

  SetF 'nextMote' ([double]0); M 'UpdateGame' @([double]0)

  $m = $motes[$motes.Count - 1]; $mt = $m.GetType()

  $mt.GetField('X').SetValue($m, $w.Left + $w.Width / 2)

  $mt.GetField('Y').SetValue($m, $w.Top + $pw.GetField('BubbleArea', $S).GetRawConstantValue() + (F 'spriteH') * 0.5)

  $mt.GetField('Bug').SetValue($m, $bug)

  SetF 'nextMote' ([double]1e12); M 'UpdateGame' @([double]0)

}

SpawnAt $false; SpawnAt $false; SpawnAt $false

Check '连续接到 3 颗金色立刻显示 3 分及倒计时' ((F 'gameScore') -eq 3 -and (Bubble) -like '3 分 · 还剩 * 秒') (Bubble)

foreach ($notice in 'StopFailure', 'Stop') {
  Ev $notice @{ sid = "game-$notice" }
  $noticeText = Bubble
  $expected = if ($notice -eq 'StopFailure') { '出错了' } else { '待验收' }
  $beforeTick = F 'lastGameSec'
  SetF 'gameStart' ([double]((F 'gameStart') - 1000)); M 'UpdateGame' @([double]0)
  Check "$notice 立即显示，下一秒自动计分不能覆盖" ((F 'lastGameSec') -lt $beforeTick -and -not (F 'bubbleIsGame') -and (F 'activeTag').Status -eq $expected -and (Bubble) -eq $noticeText) (Bubble)
  Expire-PlayBubble
  SetF 'gameStart' ([double]((F 'gameStart') - 1000)); M 'UpdateGame' @([double]0)
  Check "$notice 到期后自动恢复计分" ((F 'bubbleIsGame') -and (Bubble) -like '3 分 · 还剩 * 秒') (Bubble)
}

SpawnAt $true

Check '接到 bug 扣 2 分立即显示剩余 1 分' ((F 'gameScore') -eq 1 -and (Bubble) -like '*bug*1 分 · 还剩 * 秒') (Bubble)

SetF 'nextMote' ([double]0); M 'UpdateGame' @([double]0)

Check '没接到的继续往下落' ($motes.Count -ge 1) ''

SetF 'gameStart' ([double]((F 'clock').Elapsed.TotalMilliseconds - 31000)); M 'UpdateGame' @([double]0)

Check '30 秒到立即结算，记最高分，萤火全收回' ((-not (F 'gameOn')) -and $st.GameBest -eq 1 -and $motes.Count -eq 0 -and (Bubble) -like '时间到*1 分*新纪录*') (Bubble)

$pool = (F 'motePool').Count + (F 'bugPool').Count

Check ("小窗口放回池子复用（{0} 个）" -f $pool) ($pool -ge 1 -and $pool -le 10) ''

foreach ($notice in 'Stop', 'StopFailure') {
  Expire-PlayBubble
  M 'StartGame' $null
  SetF 'gameStart' ([double]((F 'clock').Elapsed.TotalMilliseconds - 29000))
  SetF 'nextMote' ([double]1e12); M 'UpdateGame' @([double]0)
  Ev $notice @{ sid = "end-$notice" }
  $noticeText = Bubble
  $noticeUntil = F 'bubbleUntil'
  $expected = if ($notice -eq 'Stop') { '待验收' } else { '出错了' }
  SetF 'gameStart' ([double]((F 'clock').Elapsed.TotalMilliseconds - 31000)); M 'UpdateGame' @([double]0)
  Check "最后一秒 $notice 不被自动结算覆盖" (-not (F 'gameOn') -and (F 'activeTag').Status -eq $expected -and (Bubble) -eq $noticeText -and (F 'bubbleUntil') -eq $noticeUntil) (Bubble)
  M 'AdvanceBubbleQueue' @($noticeUntil.AddSeconds(1))
  Check "$notice 展示完毕后补发结算" ((Bubble) -like '时间到*0 分*') (Bubble)
}

Expire-PlayBubble
$growthType = $asm.GetType('FireflyPet.Growth')
$nextLevel = [int]((F 'curLevel') + 1)
$st.Xp = [long]$growthType.GetMethod('TotalXp', $S).Invoke($null, @($nextLevel)) - 1
M 'StartGame' $null
SetF 'gameScore' ([int]3)
SetF 'gameStart' ([double]((F 'clock').Elapsed.TotalMilliseconds - 31000)); M 'UpdateGame' @([double]0)
Check '自动结算发奖升级时先显示升级' ((F 'curLevel') -eq $nextLevel -and (Bubble) -like '*升级啦*') (Bubble)
M 'AdvanceBubbleQueue' @([datetime]::Now.AddSeconds(10))
Check '升级到期后仍展示得分' ((Bubble) -like '时间到*3 分*') (Bubble)

# 显式旧轮结束后，新轮没有 turn 也必须拒绝旧轮迟到回调。
Ev 'UserPromptSubmit' @{ sid = 'mixed'; turn = 'A' }
Ev 'Stop' @{ sid = 'mixed'; turn = 'A' }
Ev 'UserPromptSubmit' @{ sid = 'mixed' }
$mixed = (F 'sessions')['mixed']
$currentTs = $mixed.StateTs
Ev 'PreToolUse' @{ sid = 'mixed'; turn = 'A'; tool = 'Bash'; cwd = 'old-project' }
Ev 'SessionEnd' @{ sid = 'mixed'; turn = 'A' }
Check '无 turn 新轮拒绝已结算旧轮的工具和会话结束' ((F 'sessions')['mixed'] -eq $mixed -and $mixed.CurrentTurn -eq '' -and $mixed.StateTs -eq $currentTs -and $mixed.Project -eq 'demo' -and -not $mixed.LastTool -and -not (F 'endedSessions').ContainsKey('mixed')) ''
Ev 'PreToolUse' @{ sid = 'mixed'; tool = 'Read' }
Check '无 turn 的当前工具仍被接受' ($mixed.LastTool -eq 'Read') $mixed.LastTool


"  3f) 经验上限与收尾"

$got = M 'PlayXp' @(50)

Check ("玩耍经验每天最多 10（这次给了 {0}）" -f $got) ($st.TodayPlayXp -eq 10) $st.TodayPlayXp

Check '再玩不加经验' ((M 'PlayXp' @(3)) -eq 0) ''

Expire-PlayBubble
Ev 'Notification' @{ sid = 'other'; ntype = 'permission_prompt'; msg = '请确认测试操作' }
M 'ThrowBall' $null; M 'StartGame' $null
Check '游戏仍保留常驻授权提示' ((F 'gameOn') -and (F 'bubbleSticky') -and (F 'stickySid') -eq 'other' -and (Bubble) -eq '请确认测试操作') (Bubble)
$taskIds = @('queued-1','queued-2','queued-3')
foreach ($taskId in $taskIds) { Ev 'StopFailure' @{ sid = $taskId; error = $taskId } }
$noticeQueue = $pw.GetField('bubbleQueue', $BF).GetValue($w)
Check '授权期间关键队列已满' ($noticeQueue.Count -eq 3) $noticeQueue.Count
# 给结算留 1 XP 并恰好升级，连带的升级提示也不能挤掉任务。
$st.TodayPlayXp = 9
$nextLevel = [int]((F 'curLevel') + 1)
$st.Xp = [long]$growthType.GetMethod('TotalXp', $S).Invoke($null, @($nextLevel)) - 1
SetF 'gameScore' ([int]3)
SetF 'gameStart' ([double]((F 'clock').Elapsed.TotalMilliseconds - 31000)); M 'UpdateGame' @([double]0)
Check '自动结算不顶掉常驻授权' (-not (F 'gameOn') -and (F 'bubbleSticky') -and (Bubble) -eq '请确认测试操作') (Bubble)
Check '满队列时自动结算进入独立待显槽' ($noticeQueue.Count -eq 3 -and (F 'pendingAutoGameText') -like '时间到*3 分*') ''
Check '满队列时升级另存待播，不淘汰任务' ((F 'curLevel') -eq $nextLevel -and ((F 'announce') -join '|') -like '*升级啦*') ''
Ev 'PreToolUse' @{ sid = 'other'; tool = 'Read' }
foreach ($taskId in $taskIds) {
  M 'AdvanceBubbleQueue' @([datetime]::Now.AddSeconds(15))
  Check "按顺序完整展示关键通知 $taskId" ((F 'activeTag').Sid -eq $taskId -and (F 'activeTag').Status -eq '出错了' -and (Bubble) -like "*$taskId*") (Bubble)
}
M 'AdvanceBubbleQueue' @([datetime]::Now.AddSeconds(15))
Check '三条通知读完后只补发一次自动结算' ($noticeQueue.Count -eq 0 -and (Bubble) -like '时间到*3 分*' -and $null -eq (F 'pendingAutoGameText')) (Bubble)
M 'StartGame' $null
Ev 'StopFailure' @{ sid = 'before-restart' }
SetF 'gameStart' ([double]((F 'clock').Elapsed.TotalMilliseconds - 31000)); M 'UpdateGame' @([double]0)
Check '再次自动结算仍待显' ((F 'pendingAutoGameText') -like '时间到*') ''
M 'StartGame' $null
Check '用户主动开新局清除上局待显结果' ($null -eq (F 'pendingAutoGameText') -and (Bubble) -like '*接萤火*准备*') (Bubble)

$w.Hide()

Check '藏起来时光球收回、小游戏结束' ((-not (F 'ballOn')) -and (-not (F 'gameOn'))) ''

$w.Close()

Check '关闭时小窗口都关掉' ($null -eq (F 'ball') -and (F 'motePool').Count -eq 0) ''

Remove-Item -Recurse -Force $Dir

if ($fail -eq 0) { "全部通过" } else { "$fail 项失败"; exit 1 }

