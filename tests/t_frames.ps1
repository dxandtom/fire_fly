# 动画帧使用冻结位图，透明空格允许复用，所有格子的像素都要与精灵表裁剪结果逐字节一致。
# 界面上没有半透明元素（渐变都改调画刷）
# 用法：powershell -NoProfile -STA -File tests\t_frames.ps1（只用临时数据目录，只做数值比对）
param([string]$Exe = "$PSScriptRoot\..\plugins\firefly-pet\bin\FireflyPet.exe", [string]$Dir = "$env:TEMP\ff-t-frames")
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
Add-Type -AssemblyName PresentationFramework
if (Test-Path $Dir) { Remove-Item -Recurse -Force $Dir }
New-Item -ItemType Directory $Dir | Out-Null
[IO.File]::WriteAllText("$Dir\config.json", '{"AutoStart":false,"FollowClaude":false,"AutorunHintShown":true,"SystemNotify":false,"BreakReminder":false}')
$asm = [Reflection.Assembly]::LoadFrom($Exe)
$S = [Reflection.BindingFlags]'Public,NonPublic,Static'; $I = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$prog = $asm.GetType('FireflyPet.Program')
$prog.GetField('DataDir', $S).SetValue($null, $Dir)
$prog.GetField('AppDir', $S).SetValue($null, [IO.Path]::GetDirectoryName($Exe) + '\')
$pw = $asm.GetType('FireflyPet.PetWindow')
$w = [Activator]::CreateInstance($pw, $I, $null, @($false), $null)
$fr = $pw.GetField('frames', $I).GetValue($w)
$cfg = $pw.GetField('cfg', $I).GetValue($w)
$baseRows = 48
$expectedRows = 180 # 48 base + 6 Motion48 groups x 18 + 6 reverse-wake references + 18 Life48
$expectedCols = 8
if ($cfg.Spritesheet -cne 'firefly-classic.png' -or $fr.GetLength(0) -ne $expectedRows -or $fr.GetLength(1) -ne $expectedCols) {
  throw "默认皮肤应为 $expectedRows 行 × $expectedCols 列的经典动作"
}
$sheet = [IO.Path]::Combine([IO.Path]::GetDirectoryName($Exe), 'assets', $cfg.Spritesheet)
$bmp = New-Object System.Windows.Media.Imaging.BitmapImage
$bmp.BeginInit(); $bmp.CacheOption = 'OnLoad'; $bmp.UriSource = New-Object Uri($sheet); $bmp.EndInit(); $bmp.Freeze()
$cw = 192; $ch = 208; $stride = $cw * 4
if ($bmp.PixelWidth -ne ($expectedCols * $cw) -or $bmp.PixelHeight -ne ($baseRows * $ch)) { throw '经典主图尺寸不符' }
$reference = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap($bmp, [System.Windows.Media.PixelFormats]::Pbgra32, $null, 0)
$reference.Freeze()
$a = New-Object byte[] ($stride * $ch); $b = New-Object byte[] ($stride * $ch)
$empty = New-Object byte[] ($stride * $ch)
$blankV3 = $null; $reused = 0
$bad = 0; $crop = 0; $n = 0
for ($r = 0; $r -lt $baseRows; $r++) { for ($c = 0; $c -lt $fr.GetLength(1); $c++) {
  $f = $fr.GetValue($r, $c); $n++
  if ($f -is [System.Windows.Media.Imaging.CroppedBitmap]) { $crop++ }
  if ($null -eq $f -or -not $f.IsFrozen -or $f.PixelWidth -ne $cw -or $f.PixelHeight -ne $ch -or
      $f.Format -ne [System.Windows.Media.PixelFormats]::Pbgra32) { $bad++; continue }
  $rect = New-Object System.Windows.Int32Rect(($c * $cw), ($r * $ch), $cw, $ch)
  $reference.CopyPixels($rect, $a, $stride, 0)
  $f.CopyPixels($b, $stride, 0)
  if (-not [System.Linq.Enumerable]::SequenceEqual([byte[]]$a, [byte[]]$b) -or
      [Math]::Abs($f.DpiX - $bmp.DpiX) -gt 0.001 -or [Math]::Abs($f.DpiY - $bmp.DpiY) -gt 0.001) { $bad++ }
  # 扩展行的全透明格共用一个冻结位图，每格仍独立比对像素和 DPI。
  if ($r -ge 15 -and [System.Linq.Enumerable]::SequenceEqual([byte[]]$a, [byte[]]$empty)) {
    if ($null -eq $blankV3) { $blankV3 = $f }
    elseif ([object]::ReferenceEquals($blankV3, $f)) { $reused++ }
    else { $bad++ }
  }
} }
# 每个独立 Motion48 伴随图的真帧，用其自己的 PNG 精确裁剪对比。保持旧底图 48 行的完整检查。
$assets = [IO.Path]::GetDirectoryName($sheet)
for ($g = 0; $g -lt 6; $g++) {
  $suffix = if ($g -eq 5) { 'extra' } else { "$g" }
  $companion = Join-Path $assets "firefly-classic-motion48-$suffix.png"
  $cb = New-Object System.Windows.Media.Imaging.BitmapImage
  $cb.BeginInit(); $cb.CacheOption = 'OnLoad'; $cb.UriSource = New-Object Uri($companion); $cb.EndInit(); $cb.Freeze()
  if ($cb.PixelWidth -ne ($expectedCols * $cw) -or $cb.PixelHeight -ne (18 * $ch)) { throw "伴随图尺寸不符：$companion" }
  $cref = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap($cb, [System.Windows.Media.PixelFormats]::Pbgra32, $null, 0)
  $cref.Freeze()
  for ($r = 0; $r -lt 18; $r++) { for ($c = 0; $c -lt $expectedCols; $c++) {
    $f = $fr.GetValue(($baseRows + 18 * $g + $r), $c); $n++
    if ($f -is [System.Windows.Media.Imaging.CroppedBitmap]) { $crop++ }
    if ($null -eq $f -or -not $f.IsFrozen -or $f.PixelWidth -ne $cw -or $f.PixelHeight -ne $ch -or
        $f.Format -ne [System.Windows.Media.PixelFormats]::Pbgra32) { $bad++; continue }
    $rect = New-Object System.Windows.Int32Rect(($c * $cw), ($r * $ch), $cw, $ch)
    $cref.CopyPixels($rect, $a, $stride, 0); $f.CopyPixels($b, $stride, 0)
    if (-not [System.Linq.Enumerable]::SequenceEqual([byte[]]$a, [byte[]]$b) -or
        [Math]::Abs($f.DpiX - 96) -gt 0.001 -or [Math]::Abs($f.DpiY - 96) -gt 0.001) { $bad++ }
  } }
}
# 唤醒是原休息 48 格的反向引用，不应为第二套像素或重复分配的位图。
for ($frameIdx = 0; $frameIdx -lt 48; $frameIdx++) {
  $r = [int][Math]::Floor($frameIdx / 8); $c = $frameIdx % 8
  $j = 47 - $frameIdx; $rr = [int][Math]::Floor($j / 8); $cc = $j % 8
  $f = $fr.GetValue(($baseRows + 6 * 18 + $r), $c); $n++
  $rest = $fr.GetValue(($baseRows + 2 * 18 + 2 * 6 + $rr), $cc)
  if ($null -eq $f -or -not $f.IsFrozen -or -not [object]::ReferenceEquals($rest, $f)) { $bad++ }
}
# 验证独立生命彩蛋图：SAM 6 行，零食/练习 12 行；没有改变原来的 162 行布局。
for ($g = 0; $g -lt 2; $g++) {
  $rows = if ($g -eq 0) { 6 } else { 12 }
  $companion = Join-Path $assets "firefly-classic-life48-$g.png"
  $cb = New-Object System.Windows.Media.Imaging.BitmapImage
  $cb.BeginInit(); $cb.CacheOption = 'OnLoad'; $cb.UriSource = New-Object Uri($companion); $cb.EndInit(); $cb.Freeze()
  if ($cb.PixelWidth -ne ($expectedCols * $cw) -or $cb.PixelHeight -ne ($rows * $ch)) { throw "彩蛋图尺寸不符：$companion" }
  $cref = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap($cb, [System.Windows.Media.PixelFormats]::Pbgra32, $null, 0)
  $cref.Freeze()
  for ($r = 0; $r -lt $rows; $r++) { for ($c = 0; $c -lt $expectedCols; $c++) {
    $f = $fr.GetValue((162 + 6 * $g + $r), $c); $n++
    if ($f -is [System.Windows.Media.Imaging.CroppedBitmap]) { $crop++ }
    if ($null -eq $f -or -not $f.IsFrozen -or $f.PixelWidth -ne $cw -or $f.PixelHeight -ne $ch -or
        $f.Format -ne [System.Windows.Media.PixelFormats]::Pbgra32) { $bad++; continue }
    $rect = New-Object System.Windows.Int32Rect(($c * $cw), ($r * $ch), $cw, $ch)
    $cref.CopyPixels($rect, $a, $stride, 0); $f.CopyPixels($b, $stride, 0)
    if (-not [System.Linq.Enumerable]::SequenceEqual([byte[]]$a, [byte[]]$b) -or
        [Math]::Abs($f.DpiX - 96) -gt 0.001 -or [Math]::Abs($f.DpiY - 96) -gt 0.001) { $bad++ }
  } }
}
"帧数 $n，复用空帧 $reused，仍是 CroppedBitmap 的 $crop，位图或像素/DPI 异常 $bad"

# 透明窗口里元素的 Opacity 介于 0 和 1 之间会让每次重绘漏内存：气泡淡入到一半、飞出萤火时检查整棵界面树
$say = $pw.GetMethod('Say', $I, $null, [Type[]]@([string], [int], [int], [bool]), $null)
$tick = $pw.GetMethod('Tick', $I)
$tick.Invoke($w, $null) # 先走一帧，下一帧的间隔才是这里的 20ms
$say.Invoke($w, @('测试气泡', 1, 2500, $true))
for ($k = 0; $k -lt 3; $k++) { Start-Sleep -Milliseconds 20; $tick.Invoke($w, $null) }
$pw.GetMethod('Fireflies', $I).Invoke($w, @(5))
$af = $pw.GetField('bubbleAlpha', $I)
$alpha = if ($af) { $af.GetValue($w) } else { $pw.GetField('bubbleWrap', $I).GetValue($w).Opacity } # 旧版没有 bubbleAlpha
$half = 0; $q = New-Object System.Collections.Queue; $q.Enqueue($w)
while ($q.Count) { $e = $q.Dequeue()
  if ($e -is [System.Windows.UIElement] -and $e.Opacity -gt 0 -and $e.Opacity -lt 1) { $half++ }
  foreach ($c in [System.Windows.LogicalTreeHelper]::GetChildren($e)) { if ($c -is [System.Windows.DependencyObject]) { $q.Enqueue($c) } } }
"气泡淡入进度 {0:N2}，半透明元素 {1} 个" -f $alpha, $half
if ($alpha -le 0 -or $alpha -ge 1) { "  （没测到淡入中途）" }
if ($half) { $bad++ }
$w.Close(); Remove-Item -Recurse -Force $Dir -EA SilentlyContinue
if ($crop -or $bad -or $n -ne ($expectedRows * $expectedCols) -or $reused -lt 1) { "失败"; exit 1 } else { "全部通过" }
