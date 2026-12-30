# 统一测试运行器：一键执行全部 JS / Python / PowerShell 自动化测试并汇总结果与耗时
param(
  [string]$Exe = (Join-Path (Split-Path $PSScriptRoot) 'plugins\firefly-pet\bin\FireflyPet.exe')
)
$ErrorActionPreference = 'Continue'
$root = Split-Path $PSScriptRoot
$testsDir = $PSScriptRoot

$suites = New-Object System.Collections.ArrayList

if (Test-Path (Join-Path $testsDir 't_integrations.js')) {
  [void]$suites.Add(@{ Name = 't_integrations.js'; Cmd = 'node'; Args = @((Join-Path $testsDir 't_integrations.js')) })
}
[void]$suites.Add(@{ Name = 't_event_bridge.js'; Cmd = 'node'; Args = @((Join-Path $testsDir 't_event_bridge.js')) })
if (Test-Path (Join-Path $testsDir 't_hook.py')) {
  [void]$suites.Add(@{ Name = 't_hook.py'; Cmd = 'python'; Args = @((Join-Path $testsDir 't_hook.py')) })
}
if (Test-Path (Join-Path $testsDir 't_motion48_assets.py')) {
  [void]$suites.Add(@{ Name = 't_motion48_assets.py'; Cmd = 'python'; Args = @((Join-Path $testsDir 't_motion48_assets.py')) })
}
$psTests = Get-ChildItem $testsDir -Filter 't_*.ps1' | Sort-Object Name
foreach ($f in $psTests) {
  [void]$suites.Add(@{ Name = $f.Name; Cmd = 'powershell'; Args = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $f.FullName, '-Exe', $Exe) })
}
foreach ($name in 'pipeline_async.ps1', 'queue_trim.ps1') {
  [void]$suites.Add(@{ Name = $name; Cmd = 'powershell'; Args = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $testsDir $name)) })
}

$totalSw = [Diagnostics.Stopwatch]::StartNew()
$results = New-Object System.Collections.ArrayList
$failed = 0

Write-Host ("=== FireflyPet 全量测试（共 {0} 个套件）===" -f $suites.Count)
foreach ($s in $suites) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  Write-Host ""
  Write-Host ("--- [{0}] ---" -f $s.Name)
  $suiteArgs = $s.Args
  try {
    $out = & $s.Cmd @suiteArgs 2>&1
    $code = $LASTEXITCODE
  } catch {
    $out = $_.Exception.Message
    $code = 1
  }
  $sw.Stop()
  $ok = ($code -eq 0)
  if (-not $ok) { $failed++ }
  foreach ($line in $out) { Write-Host ("  " + $line) }
  [void]$results.Add([pscustomobject]@{
    Suite = $s.Name
    Status = if ($ok) { 'PASS' } else { "FAIL($code)" }
    Ms = $sw.ElapsedMilliseconds
  })
}
$totalSw.Stop()

Write-Host ""
Write-Host "=== 测试汇总 ==="
foreach ($r in $results) {
  Write-Host ("  {0,-20} {1,-10} {2,6} ms" -f $r.Suite, $r.Status, $r.Ms)
}
Write-Host ("总计：{0}/{1} 通过，总耗时 {2} ms" -f ($suites.Count - $failed), $suites.Count, $totalSw.ElapsedMilliseconds)

if ($failed -gt 0) { exit 1 }
exit 0
