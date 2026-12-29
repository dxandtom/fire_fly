# v1.8.0 Batch C：重要气泡队列与悬停暂停、waiting 琥珀呼吸边与自定义 .wav 提示音、StatusLine 上下文 %、
# 右键菜单折叠与 config.json 安全热重载、Win11 置顶自愈、陪伴报告按端统计 ByApp
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tests\t_ux.ps1 [-Exe plugins\firefly-pet\bin\FireflyPet.exe]
param(
  [string]$Exe = "$PSScriptRoot\..\plugins\firefly-pet\bin\FireflyPet.exe",
  [string]$Dir = "$env:TEMP\ff-t-ux"
)
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'

# WPF 窗口需要 STA 线程；若 run_all.ps1 未显式传 -STA，则自重启 STA 进程执行
if ([Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') {
  & powershell -NoProfile -STA -ExecutionPolicy Bypass -File $PSCommandPath -Exe $Exe -Dir $Dir
  exit $LASTEXITCODE
}

Add-Type -AssemblyName PresentationFramework
$Exe = (Resolve-Path $Exe).Path
$realAppDir = [IO.Path]::GetDirectoryName($Exe) + '\'
$fakeAppDir = Join-Path $Dir 'app'
$fakeAssets = Join-Path $fakeAppDir 'assets'
$siblingAssets = Join-Path $fakeAppDir 'assets2'

if (Test-Path $Dir) { Remove-Item -Recurse -Force $Dir }
New-Item -ItemType Directory $Dir | Out-Null
New-Item -ItemType Directory $fakeAssets | Out-Null
New-Item -ItemType Directory $siblingAssets | Out-Null

# 复制默认精灵表到隔离 app 目录，完全不碰仓库与用户真实数据目录
Copy-Item (Join-Path $realAppDir 'assets\firefly-classic.png') (Join-Path $fakeAssets 'firefly-classic.png')

$today = (Get-Date).ToString('yyyy-MM-dd')
[IO.File]::WriteAllText("$Dir\config.json", '{"AutoStart":false,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"HideInFullscreen":false,"BreakReminder":false,"Festive":false,"Sound":false}')
# 故意使用不含 ByApp 字段的旧版 stats.json 验证向后兼容
[IO.File]::WriteAllText("$Dir\stats.json", "{`"Xp`":120,`"Completes`":3,`"Tools`":10,`"FirstMet`":`"2026-10-01`",`"Today`":`"$today`",`"History`":[{`"Day`":`"2026-10-02`",`"Completes`":1,`"Tools`":2,`"Prompts`":1,`"ClaudeSeconds`":60}]}")

$asm = [Reflection.Assembly]::LoadFrom($Exe)
$BFStatic = [Reflection.BindingFlags]'Public,NonPublic,Static'
$BFInst = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$prog = $asm.GetType('FireflyPet.Program')
$prog.GetField('DataDir', $BFStatic).SetValue($null, $Dir)
$prog.GetField('AppDir', $BFStatic).SetValue($null, $fakeAppDir + '\')
$prog.GetField('TestDate', $BFStatic).SetValue($null, $null)

$fail = 0
function Check($name, $ok, $info) {
  if ($ok) { "  ok   $name" }
  else { "  FAIL $name  $info"; $script:fail++ }
}

$pw = $asm.GetType('FireflyPet.PetWindow')
$cfgT = $asm.GetType('FireflyPet.Config')
$statsT = $asm.GetType('FireflyPet.Stats')
$sessT = $asm.GetType('FireflyPet.Session')
$deskT = $asm.GetType('FireflyPet.Desk')
$repT = $asm.GetType('FireflyPet.ReportWindow')

$w = [Activator]::CreateInstance($pw, $BFInst, $null, @($false), $null)
function F($n) { ,$pw.GetField($n, $BFInst).GetValue($w) }
function SetF($n, $v) { $pw.GetField($n, $BFInst).SetValue($w, $v) }
function UnwrapArgs([object[]]$a) {
  if ($null -eq $a) { return $null }
  $raw = New-Object object[] $a.Length
  for ($idx = 0; $idx -lt $a.Length; $idx++) {
    $v = $a[$idx]
    if ($null -ne $v) { $v = $v.PSObject.BaseObject }
    $raw[$idx] = $v
  }
  return ,$raw
}
function M($n, $a) { ,$pw.GetMethod($n, $BFInst).Invoke($w, (UnwrapArgs $a)) }
function InvokeS($m, [object[]]$a) { ,$m.Invoke($null, (UnwrapArgs $a)) }
$say3 = $pw.GetMethod('Say', $BFInst, $null, [Type[]]@([string], [int], [int]), $null)
$say4 = $pw.GetMethod('Say', $BFInst, $null, [Type[]]@([string], [int], [int], [bool]), $null)

try {
  "1) 重要气泡短队列、去重、优先级、ToolTip 与悬停暂停"
  $sayCount = @($pw.GetMethods($BFInst) | Where-Object { $_.Name -eq 'Say' }).Count
  Check 'Say 仅保留既有 3 参/4 参签名（无新增重载歧义）' ($sayCount -eq 2 -and $null -ne $say3 -and $null -ne $say4) "count=$sayCount"

  $longMsg = '这是一条非常长的重要提示气泡文本，用来确认完整内容会被绑定到 ToolTip 容器上，不被 MaxHeight 截断丢失。'
  $say3.Invoke($w, @($longMsg, 1, 4000))
  $bt = F 'bubbleText'
  $bb = F 'bubble'
  Check '首条重要气泡立即显示并绑定完整 ToolTip' ($bt.Text -eq $longMsg -and $bb.ToolTip -eq $longMsg) $bt.Text

  # importance=0 不顶掉正在显示的 importance>=1
  $say3.Invoke($w, @('阅读 foo.cs', 0, 3000))
  Check '工具动态 (importance=0) 不顶掉正在显示的重要气泡' ($bt.Text -eq $longMsg) $bt.Text

  # 去重与上限 3 条（丢弃队首最旧，保留最新 3 条）
  $say3.Invoke($w, @($longMsg, 1, 3000)) # 与当前文本重复
  $say3.Invoke($w, @('MSG-1', 1, 2000))
  $say3.Invoke($w, @('MSG-1', 1, 2000))  # 与队尾重复
  $say3.Invoke($w, @('MSG-2', 1, 2000))
  $say3.Invoke($w, @('MSG-3', 1, 2000))
  $bq = F 'bubbleQueue'
  Check '去重生效且队列容纳 3 条重要消息' ($bq.Count -eq 3 -and $bt.Text -eq $longMsg) "q=$($bq.Count)"

  $say3.Invoke($w, @('MSG-4', 1, 2000))
  Check '超过 3 条时队列上限锁定为 3' ($bq.Count -eq 3) "q=$($bq.Count)"

  # 悬停暂停与离开恢复（至少 800ms）
  SetF 'bubbleUntil' ([datetime]::Now.AddMilliseconds(250))
  M 'OnBubbleMouseEnter' @($bb, $null)
  $rem = [double](F 'bubbleRemainMs')
  SetF 'bubbleUntil' ([datetime]::Now.AddSeconds(-5))
  M 'Tick' $null
  Check '悬停气泡时暂停倒计时且不推进队列' ((F 'bubbleHover') -eq $true -and $rem -gt 0 -and $bt.Text -eq $longMsg -and $bq.Count -eq 3) "hover=$(F 'bubbleHover') text=$($bt.Text)"

  M 'OnBubbleMouseLeave' @($bb, $null)
  $leftMs = ([datetime](F 'bubbleUntil') - [datetime]::Now).TotalMilliseconds
  Check '离开气泡后恢复倒计时且不少于 800ms' ((F 'bubbleHover') -eq $false -and $leftMs -ge 650) ("leftMs={0:N0}" -f $leftMs)

  # 到期后自动推进队列并唤醒 33ms 帧率
  $tickTimer = F 'tickTimer'
  $tickTimer.Interval = [TimeSpan]::FromMilliseconds(120)
  SetF 'bubbleUntil' ([datetime]::Now.AddSeconds(-1))
  M 'Tick' $null
  Check '气泡到期自动推进到队首 (MSG-2) 并唤醒 33ms' ($bt.Text -eq 'MSG-2' -and $bq.Count -eq 2 -and $tickTimer.Interval.TotalMilliseconds -eq 33) "text=$($bt.Text) q=$($bq.Count) ms=$($tickTimer.Interval.TotalMilliseconds)"

  # force=true 与 sticky(ms=0) 立即显示并清空旧队列
  $say4.Invoke($w, @('用户点击响应', 1, 2500, $true))
  Check 'force=true 立即显示并清空队列' ($bt.Text -eq '用户点击响应' -and $bq.Count -eq 0) "text=$($bt.Text) q=$($bq.Count)"
  $say3.Invoke($w, @('排队项', 1, 2500))
  $say3.Invoke($w, @('需要你确认权限', 2, 0))
  Check 'sticky (ms=0) 立即显示且置 bubbleSticky' ($bt.Text -eq '需要你确认权限' -and (F 'bubbleSticky') -eq $true -and $bq.Count -eq 0) "text=$($bt.Text) sticky=$(F 'bubbleSticky')"
  SetF 'bubbleSticky' $false; SetF 'bubbleUntil' ([datetime]::MinValue)

  "2) waiting 琥珀色呼吸边框画刷与自定义 .wav 提示音安全校验"
  $ringBrushes = $pw.GetField('WaitRingBrushes', $BFStatic).GetValue($null)
  $allFrozen = ($null -ne $ringBrushes -and $ringBrushes.Length -eq 12)
  if ($allFrozen) {
    foreach ($br in $ringBrushes) {
      if (-not ($br -is [System.Windows.Media.SolidColorBrush]) -or (-not $br.IsFrozen)) { $allFrozen = $false; break }
    }
  }
  Check 'WaitRingBrushes 预创建 12 个已冻结 SolidColorBrush' ($allFrozen -and $ringBrushes[0].Color.A -eq 0 -and $ringBrushes[11].Color.A -eq 255) ''

  $sessMap = F 'sessions'
  $sessMap.Clear()
  $swait = [Activator]::CreateInstance($sessT, $true)
  $swait.State = 'waiting'; $swait.Last = [datetime]::Now
  $sessMap['W1'] = $swait
  $tickTimer.Interval = [TimeSpan]::FromMilliseconds(120)
  SetF 'overlay' $null; SetF 'bubbleAlpha' ([double]0); SetF 'bubbleHover' $false; M 'ClearBubbleQueue' $null
  M 'UpdateWaitRing' @('waiting')
  $badge = F 'badge'
  $inWaitIdx = [int](F 'lastWaitRingIdx')
  Check 'waiting 态切换琥珀呼吸边框且 UpdateWaitRing 不无条件拉起 33ms' ($inWaitIdx -ge 0 -and $inWaitIdx -lt 12 -and [object]::ReferenceEquals($badge.BorderBrush, $ringBrushes[$inWaitIdx]) -and $tickTimer.Interval.TotalMilliseconds -eq 120) "idx=$inWaitIdx ms=$($tickTimer.Interval.TotalMilliseconds)"
  M 'UpdateTickInterval' @([datetime]::Now, [double]5, 'waiting')
  Check 'waiting 态活跃时采用 66ms 脉冲节拍' ($tickTimer.Interval.TotalMilliseconds -eq 66) $tickTimer.Interval.TotalMilliseconds
  M 'UpdateTickInterval' @([datetime]::Now, [double]500, 'waiting')
  Check 'waiting 态离开 >=300s 时降至 250ms 节能档' ($tickTimer.Interval.TotalMilliseconds -eq 250) $tickTimer.Interval.TotalMilliseconds
  $defaultBorder = $pw.GetField('BadgeBorderDefault', $BFStatic).GetValue($null)
  M 'UpdateWaitRing' @('idle')
  Check '离开 waiting 态恢复默认已冻结透明边框' ((F 'lastWaitRingIdx') -eq -1 -and [object]::ReferenceEquals($badge.BorderBrush, $defaultBorder) -and $defaultBorder.IsFrozen) ''
  $sessMap.Clear()

  # 生成最小合法 PCM WAV（44 字节头 + 8 字节静音采样）
  $wavBytes = New-Object byte[] 52
  [Text.Encoding]::ASCII.GetBytes('RIFF').CopyTo($wavBytes, 0)
  [BitConverter]::GetBytes([int]44).CopyTo($wavBytes, 4)
  [Text.Encoding]::ASCII.GetBytes('WAVEfmt ').CopyTo($wavBytes, 8)
  [BitConverter]::GetBytes([int]16).CopyTo($wavBytes, 16)
  [BitConverter]::GetBytes([int16]1).CopyTo($wavBytes, 20)
  [BitConverter]::GetBytes([int16]1).CopyTo($wavBytes, 22)
  [BitConverter]::GetBytes([int]8000).CopyTo($wavBytes, 24)
  [BitConverter]::GetBytes([int]8000).CopyTo($wavBytes, 28)
  [BitConverter]::GetBytes([int16]1).CopyTo($wavBytes, 32)
  [BitConverter]::GetBytes([int16]8).CopyTo($wavBytes, 34)
  [Text.Encoding]::ASCII.GetBytes('data').CopyTo($wavBytes, 36)
  [BitConverter]::GetBytes([int]8).CopyTo($wavBytes, 40)
  $okWav = Join-Path $fakeAssets 'complete.wav'
  $emptyWav = Join-Path $fakeAssets 'waiting.wav'
  $bigWav = Join-Path $fakeAssets 'fail.wav'
  $sibWav = Join-Path $siblingAssets 'complete.wav'
  [IO.File]::WriteAllBytes($okWav, $wavBytes)
  [IO.File]::WriteAllBytes($emptyWav, (New-Object byte[] 0))
  $fsBig = [IO.File]::Create($bigWav); $fsBig.SetLength(2 * 1024 * 1024 + 1); $fsBig.Dispose()
  [IO.File]::WriteAllBytes($sibWav, $wavBytes)

  $resCue = $pw.GetMethod('ResolveCuePath', $BFStatic)
  $isUnder = $pw.GetMethod('IsPathUnderDir', $BFStatic)
  $resAsset = $pw.GetMethod('ResolveAssetPath', $BFStatic)
  Check 'ResolveCuePath 允许合法白名单 complete.wav' ((InvokeS $resCue @('complete', $fakeAppDir)) -eq [IO.Path]::GetFullPath($okWav)) ''
  Check 'ResolveCuePath 拒绝 0 字节 waiting.wav' ($null -eq (InvokeS $resCue @('waiting', $fakeAppDir))) ''
  Check 'ResolveCuePath 拒绝超过 2MB 的 fail.wav' ($null -eq (InvokeS $resCue @('fail', $fakeAppDir))) ''
  Check 'ResolveCuePath 拒绝非白名单与路径穿越 kind' ($null -eq (InvokeS $resCue @('..\assets2\complete.wav', $fakeAppDir)) -and $null -eq (InvokeS $resCue @('complete.wav', $fakeAppDir)) -and $null -eq (InvokeS $resCue @('COMPLETE', $fakeAppDir)) -and $null -eq (InvokeS $resCue @('other', $fakeAppDir))) ''
  Check 'IsPathUnderDir / ResolveAssetPath 拦截兄弟目录前缀绕过 (assets2)' ((-not (InvokeS $isUnder @($sibWav, $fakeAssets))) -and $null -eq (InvokeS $resAsset @('..\assets2\complete.wav', $fakeAppDir))) ''

  $resCueFile = $pw.GetMethod('ResolveCueFile', $BFStatic)
  $rcArgs = UnwrapArgs @('complete', $fakeAppDir, [long]0, [datetime]::MinValue)
  Check 'ResolveCueFile 既有 4 参反射签名保持兼容' (($resCueFile.Invoke($null, $rcArgs)) -eq [IO.Path]::GetFullPath($okWav) -and $rcArgs[2] -eq 52) ''

  $cfg = F 'cfg'
  $cfg.Sound = $false
  Check 'cfg.Sound=false 时 PlayCue 不播放' ((M 'PlayCue' @('complete')) -eq $false) ''
  $cfg.Sound = $true
  $swCue = [Diagnostics.Stopwatch]::StartNew()
  $played1 = M 'PlayCue' @('complete')
  $cueCallMs = $swCue.ElapsedMilliseconds
  $played2 = M 'PlayCue' @('complete') # 冷却期/在途拦截连放
  $null = M 'PlayCue' @('fail')        # >2MB 回退静默且不记冷却
  $badHdrWav = Join-Path $fakeAssets 'fail.wav'
  Start-Sleep -Milliseconds 150
  $lastCueMap = F 'lastCueAt'
  $cueLockObj = F 'cueLock'
  $hasComplete = $false; $hasFailBig = $false
  [Threading.Monitor]::Enter($cueLockObj)
  try { $hasComplete = $lastCueMap.ContainsKey('complete'); $hasFailBig = $lastCueMap.ContainsKey('fail') }
  finally { [Threading.Monitor]::Exit($cueLockObj) }
  [IO.File]::WriteAllBytes($badHdrWav, [Text.Encoding]::ASCII.GetBytes('NOT_A_VALID_RIFF_WAVE_FILE'))
  $swBad = [Diagnostics.Stopwatch]::StartNew()
  $null = M 'PlayCue' @('fail')
  $badCallMs = $swBad.ElapsedMilliseconds
  Start-Sleep -Milliseconds 150
  $hasFailBadHdr = $false
  [Threading.Monitor]::Enter($cueLockObj)
  try { $hasFailBadHdr = $lastCueMap.ContainsKey('fail') }
  finally { [Threading.Monitor]::Exit($cueLockObj) }
  Check 'PlayCue 异步不阻塞 UI、合法 WAV 记冷却并拦截连放、超限及无效 RIFF 头静默不记冷却' ($played1 -eq $true -and $played2 -eq $false -and $cueCallMs -lt 200 -and $badCallMs -lt 200 -and $hasComplete -and (-not $hasFailBig) -and (-not $hasFailBadHdr)) "p1=$played1 p2=$played2 ms=$cueCallMs/$badCallMs c=$hasComplete fb=$hasFailBig fh=$hasFailBadHdr"
  $cfg.Sound = $false

  "3) 悬停 StatusLine() 显示活跃会话上下文 %"
  $lineIdle = M 'StatusLine' $null
  Check '无活跃会话时 StatusLine 不含上下文后缀' ($lineIdle -notlike '*上下文*') $lineIdle
  $sctx = [Activator]::CreateInstance($sessT, $true)
  $sctx.State = 'running'; $sctx.Last = [datetime]::Now; $sctx.CtxTokens = 50000; $sctx.CtxLimit = 200000
  $sessMap['C1'] = $sctx
  $lineCtx = M 'StatusLine' $null
  Check '活跃会话 CtxTokens>0 时 StatusLine 追加上下文百分比' ($lineCtx -like '* · 上下文 25%*') $lineCtx
  $sctx.CtxTokens = 200000; $sctx.CtxLimit = 1000000
  $line1m = M 'StatusLine' $null
  Check '1M 窗口上下文百分比计算准确 (20%)' ($line1m -like '* · 上下文 20%*') $line1m
  $sessMap.Clear()

  "4) Config.Sanitize() 边界校验与 TryReloadConfig() 安全热重载"
  $badCfg = [Activator]::CreateInstance($cfgT)
  $badCfg.Scale = [double]::NaN; $badCfg.Sanitize()
  $nanScale = $badCfg.Scale
  $badCfg.Scale = 0.05; $badCfg.BreakMinutes = 1; $badCfg.StuckMinutes = 1; $badCfg.ContextWindow = 500
  $badCfg.Bubbles = 'INVALID'; $badCfg.PetName = "  A`r`n`tB" + ('X' * 40)
  $badCfg.Spritesheet = '..\evil.png'
  $apps = New-Object 'System.Collections.Generic.List[string]'
  $apps.Add('   '); $apps.Add("MyApp`r`n"); $apps.Add('myapp'); $apps.Add(('Z' * 80))
  for ($i = 0; $i -lt 80; $i++) { $apps.Add("tool-$i") }
  $badCfg.ExtraApps = $apps
  $badCfg.Sanitize()
  Check 'Scale 非有限回退 0.7、下界限幅 0.3' ($nanScale -eq 0.7 -and $badCfg.Scale -eq 0.3) "$nanScale / $($badCfg.Scale)"
  Check 'Break/Stuck/ContextWindow 下界限幅' ($badCfg.BreakMinutes -eq 5 -and $badCfg.StuckMinutes -eq 2 -and $badCfg.ContextWindow -eq 10000) "$($badCfg.BreakMinutes)/$($badCfg.StuckMinutes)/$($badCfg.ContextWindow)"
  Check 'Bubbles 非法枚举回退 all、PetName 去控字符并截断 <=24' ($badCfg.Bubbles -eq 'all' -and $badCfg.PetName.Length -eq 24 -and $badCfg.PetName.StartsWith('AB')) $badCfg.PetName
  Check 'Spritesheet 拒绝 ../ 穿越回退默认皮肤' ($badCfg.Spritesheet -eq 'firefly-classic.png') $badCfg.Spritesheet
  Check 'ExtraApps 去空/去控/不区分大小写去重/<=64项/单项<=64字' ($badCfg.ExtraApps.Count -eq 64 -and $badCfg.ExtraApps[0] -eq 'MyApp' -and $badCfg.ExtraApps[1].Length -eq 64) "cnt=$($badCfg.ExtraApps.Count)"

  # 上界与允许 0、Spritesheet 各类非法输入及空字符串
  $badCfg.Scale = 9.9; $badCfg.BreakMinutes = 999; $badCfg.StuckMinutes = 999; $badCfg.ContextWindow = 99999999
  $badCfg.Spritesheet = 'C:\Windows\evil.png'; $badCfg.Sanitize()
  $hiOk = ($badCfg.Scale -eq 2.0 -and $badCfg.BreakMinutes -eq 480 -and $badCfg.StuckMinutes -eq 240 -and $badCfg.ContextWindow -eq 10000000 -and $badCfg.Spritesheet -eq 'firefly-classic.png')
  $badCfg.BreakMinutes = 0; $badCfg.StuckMinutes = 0; $badCfg.ContextWindow = 0; $badCfg.Spritesheet = ''
  $badCfg.Sanitize()
  $zeroOk = ($badCfg.BreakMinutes -eq 0 -and $badCfg.StuckMinutes -eq 0 -and $badCfg.ContextWindow -eq 0 -and $badCfg.Spritesheet -ceq 'firefly-classic.png')
  $aliases = @{
    'firefly-spritesheet.png' = 'firefly-classic.png'
    'firefly-motion-v3.png' = 'firefly-classic.png'
    'firefly-v3-casual.png' = 'firefly-casual.png'
    'firefly-v3-military.png' = 'firefly-military.png'
  }
  foreach ($old in $aliases.Keys) {
    foreach ($file in @($old, $old.ToUpperInvariant())) {
      $badCfg.Spritesheet = $file
      $badCfg.Sanitize()
      Check "旧皮肤名 $file 自动迁移" ($badCfg.Spritesheet -ceq $aliases[$old]) $badCfg.Spritesheet
    }
  }
  $badCfg.Spritesheet = 'My-Firefly-v3-Casual.PNG'
  $badCfg.Sanitize()
  Check '相似的自定义 PNG 名称和大小写保持原样' ($badCfg.Spritesheet -ceq 'My-Firefly-v3-Casual.PNG') $badCfg.Spritesheet
  $isValidSheet = $cfgT.GetMethod('IsValidSpritesheetName', $BFStatic)
  $sheetMatrix = (InvokeS $isValidSheet @('')) `
    -and (InvokeS $isValidSheet @('alt-skin.png')) `
    -and (-not (InvokeS $isValidSheet @('sub/a.png'))) `
    -and (-not (InvokeS $isValidSheet @('sub\a.png'))) `
    -and (-not (InvokeS $isValidSheet @('C:\a.png'))) `
    -and (-not (InvokeS $isValidSheet @('..png'))) `
    -and (-not (InvokeS $isValidSheet @('a..b.png'))) `
    -and (-not (InvokeS $isValidSheet @('a.jpg'))) `
    -and (-not (InvokeS $isValidSheet @("a`0.png")))
  Check '上界限幅、0 值保留与 Spritesheet 严格单段 .png 校验' ($hiOk -and $zeroOk -and $sheetMatrix) "$hiOk/$zeroOk/$sheetMatrix"

  # 负值归 0、Windows 保留设备名拦截、代理对安全截断
  $negCfg = [Activator]::CreateInstance($cfgT)
  $negCfg.BreakMinutes = -10; $negCfg.StuckMinutes = -3; $negCfg.ContextWindow = -999
  $emoji = [char]::ConvertFromUtf32(0x1F525) # UTF-16 代理对 (Length=2)
  $negCfg.PetName = ('A' * 23) + $emoji
  $negCfg.Sanitize()
  $safeTrunc = $cfgT.GetMethod('SafeTruncate', $BFStatic)
  $bStr = ('B' * 63) + $emoji
  $cStr = ('C' * 62) + $emoji
  $truncEmoji = InvokeS $safeTrunc @($bStr, 63)
  $truncSplit = InvokeS $safeTrunc @($cStr, 63)
  $reservedBlocked = (-not (InvokeS $isValidSheet @('CON.png'))) `
    -and (-not (InvokeS $isValidSheet @('nul.png'))) `
    -and (-not (InvokeS $isValidSheet @('PRN.extra.png'))) `
    -and (-not (InvokeS $isValidSheet @('COM1.png'))) `
    -and (-not (InvokeS $isValidSheet @('lpt9.png'))) `
    -and (InvokeS $isValidSheet @('console.png'))
  Check 'Config.Sanitize 负值归 0、拦截保留设备名且 SafeTruncate 不劈断代理对' ($negCfg.BreakMinutes -eq 0 -and $negCfg.StuckMinutes -eq 0 -and $negCfg.ContextWindow -eq 0 -and $reservedBlocked -and $negCfg.PetName.Length -eq 23 -and (-not [char]::IsHighSurrogate($negCfg.PetName[22])) -and $truncEmoji.Length -eq 63 -and (-not [char]::IsHighSurrogate($truncEmoji[62])) -and $truncSplit.Length -eq 62) "neg=$($negCfg.BreakMinutes)/$($negCfg.StuckMinutes)/$($negCfg.ContextWindow) res=$reservedBlocked len=$($negCfg.PetName.Length)"

  # TryReloadConfig 合法热重载与非法 JSON 保留旧配置
  $cfgPath = Join-Path $Dir 'config.json'
  [IO.File]::WriteAllText($cfgPath, '{"Scale":1.25,"PetName":"小萤","Bubbles":"brief","Spritesheet":"../hack.png","ExtraApps":["WeBotClaw","webotclaw"],"AutoStart":false,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"HideInFullscreen":false,"BreakReminder":false,"Festive":false}', (New-Object Text.UTF8Encoding $false))
  $tickTimer.Interval = [TimeSpan]::FromMilliseconds(120)
  $reloaded = M 'TryReloadConfig' $null
  $cfgNow = F 'cfg'
  $tray = F 'tray'
  $trayOk = ($null -eq $tray) -or ($tray.Text -like '小萤*')
  Check 'TryReloadConfig 生效并同步缩放/名称/清洗皮肤/托盘文本/唤醒帧率' ($reloaded -eq $true -and $cfgNow.Scale -eq 1.25 -and [double](F 'scale') -eq 1.25 -and $cfgNow.PetName -eq '小萤' -and $w.Title -eq '小萤' -and $cfgNow.Spritesheet -eq 'firefly-classic.png' -and $cfgNow.ExtraApps.Count -eq 1 -and $trayOk -and $tickTimer.Interval.TotalMilliseconds -eq 33) "reloaded=$reloaded scale=$(F 'scale') name=$($cfgNow.PetName)"

  $generation = F 'skinGeneration'
  $cfgNow.Spritesheet = 'Firefly-Spritesheet.PNG'
  $legacyJson = [IO.File]::ReadAllText($cfgPath).Replace('../hack.png', 'FIREFLY-MOTION-V3.PNG')
  [IO.File]::WriteAllText($cfgPath, $legacyJson, (New-Object Text.UTF8Encoding $false))
  $reloaded = M 'TryReloadConfig' $null
  Check '热重载比较规范名，同一皮肤的旧别名不重新解码' ($reloaded -and (F 'cfg').Spritesheet -ceq 'firefly-classic.png' -and
    (F 'skinGeneration') -eq $generation) (F 'skinGeneration')

  [IO.File]::WriteAllText($cfgPath, '{ broken json !!!', (New-Object Text.UTF8Encoding $false))
  $badReload = M 'TryReloadConfig' $null
  [IO.File]::WriteAllText($cfgPath, '[1,2,3]', (New-Object Text.UTF8Encoding $false))
  $arrReload = M 'TryReloadConfig' $null
  $cfgAfterBad = F 'cfg'
  Check 'TryReloadConfig 遇非法 JSON 或非对象根节点时保留旧配置' ($badReload -eq $false -and $arrReload -eq $false -and $cfgAfterBad.PetName -eq '小萤' -and $cfgAfterBad.Scale -eq 1.25) ''
  [IO.File]::WriteAllText($cfgPath, ('{"PetName":"' + ('x' * (260 * 1024)) + '"}'), (New-Object Text.UTF8Encoding $false))
  $bigReload = M 'TryReloadConfig' $null
  Check 'TryReloadConfig 拒绝超过 256KB 的配置文件并保留旧配置' ($bigReload -eq $false -and (F 'cfg').PetName -eq '小萤') ''

  "5) 右键菜单折叠分层与 Win11 置顶自愈"
  $menu = M 'BuildMenu' $null
  $topHeaders = @(); $topMap = @{}
  foreach ($it in $menu.Items) {
    if ($it -is [System.Windows.Controls.MenuItem]) {
      $h = [string]$it.Header
      $topHeaders += $h
      $topMap[$h] = $it
    }
  }
  $appSubs = @(); if ($topMap.ContainsKey('外观与显示')) { foreach ($s in $topMap['外观与显示'].Items) { if ($s -is [System.Windows.Controls.MenuItem]) { $appSubs += [string]$s.Header } } }
  $startSubs = @(); if ($topMap.ContainsKey('启动与跟随')) { foreach ($s in $topMap['启动与跟随'].Items) { if ($s -is [System.Windows.Controls.MenuItem]) { $startSubs += [string]$s.Header } } }
  Check '右键菜单包含「外观与显示」完整次级项' (($appSubs -contains '大小') -and ($appSubs -contains '外观 / 皮肤') -and ($appSubs -contains '像素清晰（边缘更锐利）') -and ($appSubs -contains '视线跟随鼠标') -and ($appSubs -contains '气泡') -and ($appSubs -like '散步模式*') -and ($appSubs -like '坐在窗口上*') -and ($appSubs -contains '全屏时自动隐藏')) ($appSubs -join ',')
  Check '右键菜单包含「启动与跟随」及「编辑 config.json…」' (($startSubs -contains '收到会话事件时自动出现') -and ($startSubs -contains '跟随桌面端出现 / 退出') -and ($startSubs -contains '开机自启（打开 AI 桌面端时自动出现）') -and ($startSubs -contains '编辑 config.json…')) ($startSubs -join ',')
  $leaked = @($topHeaders | Where-Object { $appSubs -contains $_ -or $startSubs -contains $_ })
  Check '四项快捷入口可见，外观和启动子项不重复出现在顶层（MenuItem <= 20）' (
    $topHeaders.Count -le 20 -and $leaked.Count -eq 0 -and $topHeaders -contains '最近任务…' -and
    $topHeaders -contains '运行状态…' -and $topHeaders -contains '专注 30 分钟' -and $topHeaders -contains '暂时让开 10 秒（鼠标中键）'
  ) "top=$($topHeaders.Count) leaked=$($leaked -join ',')"

  $ensureTop = $deskT.GetMethod('EnsureTopmostNoActivate', $BFStatic)
  Check 'Desk.EnsureTopmostNoActivate 存在且 Zero 句柄安全返回 false' ($null -ne $ensureTop -and (InvokeS $ensureTop @([IntPtr]::Zero)) -eq $false) ''
  M 'HealTopmostIfNeeded' @('running', 'waiting')
  Check 'HealTopmostIfNeeded 在未显示状态下安全返回不抛异常' $true ''

  "6) 陪伴报告按端统计 ByApp（归一/累计/跨日/旧 JSON 兼容/ReportWindow 渲染）"
  $normApp = $statsT.GetMethod('NormalizeAppKey', $BFStatic)
  $normOk = ((InvokeS $normApp @('')) -eq 'claude') `
    -and ((InvokeS $normApp @($null)) -eq 'claude') `
    -and ((InvokeS $normApp @('Antigravity')) -eq 'antigravity') `
    -and ((InvokeS $normApp @('AGY')) -eq 'antigravity') `
    -and ((InvokeS $normApp @('CODEX')) -eq 'codex') `
    -and ((InvokeS $normApp @('Cursor IDE!../')) -eq 'cursoride') `
    -and ((InvokeS $normApp @('abcdefghijklmnopqrstuvwxyz')).Length -eq 20) `
    -and ((InvokeS $normApp @('中文!!!')) -eq 'claude')
  Check 'Stats.NormalizeAppKey 归一与安全清洗符合约定' $normOk ''

  $st = F 'stats'
  Check '旧版 stats.json 缺失 ByApp 字段时反序列化可空安全' ($null -ne $st.ByAppCompletes -and $null -ne $st.ByAppTools -and $null -ne $st.TodayByAppCompletes -and $null -ne $st.TodayByAppTools) ''

  $applyM = $pw.GetMethod('Apply', $BFInst)
  function SendEv($ev, $sid, $app) {
    $d = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    $ms = [long]([datetime]::UtcNow - [datetime]'1970-01-01').TotalMilliseconds
    $d['ev'] = $ev; $d['sid'] = $sid; $d['app'] = $app; $d['tool'] = 'Read'; $d['cwd'] = 'demo'; $d['ts'] = $ms
    $applyM.Invoke($w, @($d.PSObject.BaseObject, $ms, $false)) | Out-Null
  }
  SendEv 'PostToolUse' 'S_AGY' 'antigravity'
  SendEv 'PostToolUseFailure' 'S_AGY' 'antigravity'
  SendEv 'Stop' 'S_AGY' 'antigravity'
  SendEv 'PostToolUse' 'S_CDX' 'codex'
  SendEv 'Stop' 'S_CLD' ''
  Check 'Apply 正确累计 ByAppCompletes / ByAppTools 及当日计数' (
    $st.ByAppCompletes['antigravity'] -eq 1 -and
    $st.ByAppTools['antigravity'] -eq 2 -and
    $st.ByAppTools['codex'] -eq 1 -and
    $st.ByAppCompletes['claude'] -eq 1 -and
    $st.TodayByAppCompletes['antigravity'] -eq 1 -and
    $st.TodayByAppTools['antigravity'] -eq 2
  ) ''

  # Days() 包含今日 ByApp 且 ReportWindow.ShowPeriod 渲染按端分布行
  $daysM = $repT.GetMethod('Days', $BFStatic)
  $todayList = InvokeS $daysM @($st, [datetime]::Today, [datetime]::Today)
  Check 'ReportWindow.Days 包含今日按端统计' ($todayList.Count -eq 1 -and $todayList[0].ByAppTools['antigravity'] -eq 2 -and $todayList[0].ByAppCompletes['antigravity'] -eq 1) ''

  $rw = New-Object $repT.FullName ($st, '小萤', 'day')
  $rw.ShowPeriod('day')
  function Collect-Texts($el) {
    $res = @()
    if ($el -is [System.Windows.Controls.TextBlock]) { $res += $el.Text }
    if ($el -is [System.Windows.DependencyObject]) {
      foreach ($ch in [System.Windows.LogicalTreeHelper]::GetChildren($el)) { $res += Collect-Texts $ch }
    }
    return $res
  }
  $repTexts = (Collect-Texts $rw.Body) -join "`n"
  $rw.Close()
  Check 'ReportWindow.ShowPeriod 渲染按端分布行' ($repTexts -like '*按端分布：*Antigravity 1 任务 / 2 工具*' -and $repTexts -like '*Claude 1 任务 / 0 工具*' -and $repTexts -like '*Codex 0 任务 / 1 工具*') $repTexts

  # RollDay() 归档并重置当日 ByApp 字典，同时保留跨日累计与历史汇总
  $yesterday = [datetime]::Today.AddDays(-1).ToString('yyyy-MM-dd')
  $st.Today = $yesterday
  M 'RollDay' $null
  $histEntry = $st.History | Where-Object { $_.Day -eq $yesterday } | Select-Object -First 1
  Check 'RollDay 归档当日 ByApp 到 History 并重置当日字典' (
    $null -ne $histEntry -and
    $histEntry.ByAppCompletes['antigravity'] -eq 1 -and
    $histEntry.ByAppTools['antigravity'] -eq 2 -and
    $st.TodayByAppCompletes.Count -eq 0 -and
    $st.TodayByAppTools.Count -eq 0 -and
    $st.ByAppCompletes['antigravity'] -eq 1
  ) ''

  # 显式 null 字典也不崩溃
  $stNull = [Activator]::CreateInstance($statsT)
  $stNull.ByAppCompletes = $null; $stNull.ByAppTools = $null; $stNull.TodayByAppCompletes = $null; $stNull.TodayByAppTools = $null
  $rw2 = New-Object $repT.FullName ($stNull, '小萤', 'year')
  $rw2.ShowPeriod('year')
  $repTexts2 = (Collect-Texts $rw2.Body) -join "`n"
  $rw2.Close()
  Check 'ReportWindow 面对 null 按端字典不崩溃且隐藏空分布行' ($repTexts2 -notlike '*按端分布：*') ''

  # ByApp key 上限（MaxAppKeys=32，溢出归入 other）与饱和加法不溢出
  $addAppM = $statsT.GetMethod('AddAppCount', $BFStatic)
  $cloneAppM = $statsT.GetMethod('CloneAppMap', $BFStatic)
  $capMap = New-Object 'System.Collections.Generic.Dictionary[string,int]'
  for ($i = 0; $i -lt 36; $i++) {
    $aArgs = UnwrapArgs @($capMap, "app-$i", 1)
    $addAppM.Invoke($null, $aArgs) | Out-Null
    $capMap = $aArgs[0]
  }
  $satArgs1 = UnwrapArgs @($capMap, 'app-0', ([int]::MaxValue - 1))
  $addAppM.Invoke($null, $satArgs1) | Out-Null
  $satArgs2 = UnwrapArgs @($satArgs1[0], 'app-0', 500)
  $addAppM.Invoke($null, $satArgs2) | Out-Null
  $capMap = $satArgs2[0]
  $cloned = $cloneAppM.Invoke($null, (UnwrapArgs @($capMap)))
  $mergeM = $repT.GetMethod('MergeAppMap', $BFStatic)
  $merged = New-Object 'System.Collections.Generic.Dictionary[string,int]'
  $mergeM.Invoke($null, (UnwrapArgs @($merged, $capMap))) | Out-Null
  $mergeM.Invoke($null, (UnwrapArgs @($merged, $capMap))) | Out-Null
  Check 'ByApp 超过 32 个 key 归入 other 且 Add/Clone/Merge 饱和加法不溢出' ($capMap.ContainsKey('other') -and $capMap['other'] -eq 4 -and $capMap.Count -eq 33 -and $capMap['app-0'] -eq [int]::MaxValue -and $cloned['app-0'] -eq [int]::MaxValue -and $merged['app-0'] -eq [int]::MaxValue -and $merged['other'] -eq 8) "cnt=$($capMap.Count) other=$($capMap['other']) app0=$($capMap['app-0']) m0=$($merged['app-0'])"
} finally {
  if ($w) { try { $w.Close() } catch { } }
  Check '关闭窗口后 configWatcher 与 activeCuePlayer 已安全释放' ($null -eq (F 'configWatcher') -and $null -eq (F 'activeCuePlayer')) ''
  Remove-Item -Recurse -Force $Dir -ErrorAction SilentlyContinue
}

if ($fail -eq 0) { "全部通过" } else { "$fail 项失败"; exit 1 }
