#requires -Version 5.1
# 仅在内存中编译队列裁剪方法，无需加载或启动桌宠。
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) { throw 'The read-only replacement test requires Windows.' }
$source = Join-Path $PSScriptRoot '../src/Hook/HookRunner.cs'
$inTrim = $false
$body = foreach ($line in [IO.File]::ReadLines($source)) {
    if ($line -match '^        const long MaxEventsBytes\b') { $line }
    if ($line -match '^        static void TrimEvents\(') { $inTrim = $true }
    if ($inTrim) {
        $line
        if ($line -eq '        }') { break }
    }
}
Add-Type -TypeDefinition @"
using System;
using System.IO;
public static class QueueTrimTest {
    public static void Trim(string file) { TrimEvents(file); }
    $($body -join [Environment]::NewLine)
}
"@

$dir = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('ff-trim-' + [guid]::NewGuid().ToString('N'))))
$file = Join-Path $dir.FullName 'events.jsonl'
$work = "$file.compacting"
$stage = "$work.tmp"
function Assert-QueueBytes([string] $expected) {
    $stream = [IO.File]::OpenRead($file)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $actual = $sha.ComputeHash($stream)
        $want = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($expected))
        if (-not [Linq.Enumerable]::SequenceEqual($actual, $want)) {
            throw "Unexpected queue content ($($stream.Length) bytes)"
        }
    } finally { $stream.Dispose(); $sha.Dispose() }
    if ([IO.File]::Exists($stage) -or [IO.File]::Exists($work)) { throw 'Unexpected staging file' }
}
try {
    $prefix = ('x' * (1MB - 1)) + "`n"
    $last = '{"sid":"最近"}' + "`r`n"
    $pad = 'a' * (128KB - [Text.Encoding]::UTF8.GetByteCount($last) - 11)
    $exact = '{"pad":"' + $pad + '"}' + "`n" + $last
    foreach ($case in @(
        @{ input = $prefix; expected = $prefix }
        @{ input = $prefix + $exact; expected = $exact }
        @{ input = $prefix + 'x' + $exact; expected = $last }
        @{ input = $prefix + ('x' * (128KB + 1)); expected = '' }
    )) {
        [IO.File]::WriteAllText($file, $case.input)
        [QueueTrimTest]::Trim($file)
        Assert-QueueBytes $case.expected
    }

    # A read-only source can be moved, but Windows rejects the final File.Replace.
    $original = $prefix + ('多字节' * 64KB) + "`n" + $last + '{"sid":"partial'
    [IO.File]::WriteAllText($file, $original)
    [IO.File]::SetAttributes($file, [IO.FileAttributes]::ReadOnly)
    try {
        [QueueTrimTest]::Trim($file)
        throw 'Replacement should have failed'
    } catch [UnauthorizedAccessException] { }
    Assert-QueueBytes $original
    [IO.File]::SetAttributes($file, [IO.FileAttributes]::Normal)
    [IO.File]::Move($file, $work)
    [IO.File]::WriteAllText($stage, 'partial')
    [QueueTrimTest]::Trim($file)
    Assert-QueueBytes $last
    Write-Output 'C# queue trim OK'
} finally {
    foreach ($path in @($file, $work, $stage)) {
        if ([IO.File]::Exists($path)) {
            [IO.File]::SetAttributes($path, [IO.FileAttributes]::Normal)
            [IO.File]::Delete($path)
        }
    }
    $dir.Delete()
}
