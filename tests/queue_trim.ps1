#requires -Version 5.1
# 仅在内存中编译 Hook 的队列锁、裁剪和追加方法，无需加载或启动桌宠。
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) { throw 'The read-only replacement test requires Windows.' }
$source = Join-Path $PSScriptRoot '../src/Hook/HookRunner.cs'
$inTrim = $false
$body = foreach ($line in [IO.File]::ReadLines($source)) {
    if ($line -match '^        const long MaxEventsBytes\b') { $inTrim = $true }
    if ($line -match '^        static bool ReadAutoStart\(') { break }
    if ($inTrim) { $line }
}
$storage = Join-Path $PSScriptRoot '../src/Model/Storage.cs'
function Get-QueueSourceBlock([string] $file, [string] $first, [string] $last) {
    $include = $false
    foreach ($line in [IO.File]::ReadLines($file)) {
        if ($line -eq $first) { $include = $true }
        if ($include) {
            $line
            if ($line -eq $last) { break }
        }
    }
}
$mini = Join-Path $PSScriptRoot '../src/Hook/MiniJson.cs'
$miniSource = Get-QueueSourceBlock $mini '    static class MiniJson' '    }'
$turnSource = Get-QueueSourceBlock $source '    static class TurnFingerprints' '    }'
$normalizeApp = Get-QueueSourceBlock $storage '        public static string NormalizeAppKey(string app)' '        }'
$inChecked = $false
$checkedSource = foreach ($line in [IO.File]::ReadLines($storage)) {
    if ($line -eq '    static class CheckedFile') { $inChecked = $true }
    if ($inChecked) {
        $line
        if ($line -eq '    }') { break }
    }
}
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
public static class QueueTrimTest {
    static class Stats {
        $($normalizeApp -join [Environment]::NewLine)
    }
    $($miniSource -join [Environment]::NewLine)
    $($turnSource -join [Environment]::NewLine)
    public static void Trim(string file) { TrimEvents(file); }
    public static void Append(string file, string line) { AppendEvent(file, line); }
    public static string FileId(string file) {
        using (var stream = File.OpenRead(file)) return CheckedFile.Identity(stream);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern byte CreateSymbolicLinkW(string path, string target, uint flags);
    $($checkedSource -join [Environment]::NewLine)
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
function Test-OccupiedQueue([string] $kind) {
    $outside = Join-Path $dir.FullName 'outside'
    $taken = Join-Path $dir.FullName 'events.processing.jsonl'
    $line = '{"ev":"PostToolUse","sid":"hook"}' + [char]10
    $fileTarget = $kind -in 'file', 'hardlink'
    foreach ($slot in @($work, $file)) {
        $target = if ($kind -eq 'directory') { $slot } else { $outside }
        $keep = if ($fileTarget) { $target } else { Join-Path $target 'keep.txt' }
        try {
            if (-not $fileTarget) { [void][IO.Directory]::CreateDirectory($target) }
            $expected = 'untouched'
            [IO.File]::WriteAllText($keep, $expected)
            if ($kind -eq 'junction') {
                $null = New-Item -ItemType Junction -Path $slot -Value $target
            } elseif ($kind -eq 'hardlink') {
                $null = New-Item -ItemType HardLink -Path $slot -Value $target
            } elseif ($kind -eq 'file' -and [QueueTrimTest]::CreateSymbolicLinkW($slot, $target, 2) -eq 0 -and
                      [QueueTrimTest]::CreateSymbolicLinkW($slot, $target, 0) -eq 0) {
                Write-Output 'SKIP file symlink fixture (requires developer mode or privilege)'
                return
            }
            $attributes = [IO.File]::GetAttributes($slot)
            if ($slot -eq $work) {
                foreach ($initial in @($null, '', $line, ($prefix + $exact))) {
                    if ($null -ne $initial) { [IO.File]::WriteAllText($file, $initial) }
                    [QueueTrimTest]::Append($file, $line)
                    if (([IO.File]::GetAttributes($file) -band ([IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint)) -ne 0) {
                        throw "Hook published an unsafe live queue for $kind"
                    }
                    [IO.File]::Move($file, $taken)
                    if ([IO.File]::ReadAllText($taken) -cne ([string]$initial + $line)) { throw "Lost Hook data for $kind" }
                    [IO.File]::Delete($taken)
                }
            } else {
                try {
                    [QueueTrimTest]::Append($file, $line)
                    throw "Hook accepted a $kind live queue"
                } catch [IO.IOException] { }
                if ($kind -eq 'hardlink') {
                    if ([IO.File]::ReadAllText($keep) -cne $expected) { throw 'Hook wrote to the linked sentinel' }
                    $expected = $prefix + $exact
                    [IO.File]::WriteAllText($keep, $expected)
                    try {
                        [QueueTrimTest]::Append($file, $line)
                        throw 'Hook accepted an oversized linked queue'
                    } catch [IO.IOException] { }
                    if ([IO.File]::Exists($work)) { throw 'Hook claimed the linked queue for compaction' }
                }
            }
            if ($kind -eq 'hardlink' -and [QueueTrimTest]::FileId($slot) -ne [QueueTrimTest]::FileId($keep)) {
                throw "Hook replaced the hard link at $slot"
            }
            if ([IO.File]::GetAttributes($slot) -ne $attributes -or
                -not [Linq.Enumerable]::SequenceEqual([IO.File]::ReadAllBytes($keep), [Text.Encoding]::UTF8.GetBytes($expected)) -or
                [IO.File]::Exists("$file.lock") -or [IO.File]::Exists($stage)) { throw "Hook disturbed $kind at $slot" }
        } finally {
            if ($fileTarget) { [IO.File]::Delete($slot) }
            if ($kind -eq 'junction' -and [IO.Directory]::Exists($slot)) { [IO.Directory]::Delete($slot) }
            [IO.File]::Delete($keep)
            if (-not $fileTarget) { [IO.Directory]::Delete($target) }
            [IO.File]::Delete($taken)
        }
    }
    if ($kind -eq 'hardlink') {
        try {
            [IO.File]::WriteAllText($outside, 'untouched')
            $null = New-Item -ItemType HardLink -Path $stage -Value $outside
            [IO.File]::WriteAllText($work, $prefix + $exact)
            [QueueTrimTest]::Append($file, $line)
            if ([IO.File]::ReadAllText($file) -cne ($prefix + $exact + $line) -or [IO.File]::Exists($work) -or
                [QueueTrimTest]::FileId($stage) -ne [QueueTrimTest]::FileId($outside) -or
                [IO.File]::ReadAllText($outside) -cne 'untouched') { throw 'Unsafe cleanup of linked compaction stage' }
        } finally {
            [IO.File]::Delete($stage)
            [IO.File]::Delete($outside)
            [IO.File]::Delete($file)
        }
    }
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

    # Backpressure preserves both the live queue and an interrupted compaction.
    $future = [long]([datetime]::UtcNow.AddSeconds(30) - [datetime]'1970-01-01').TotalMilliseconds
    [IO.File]::WriteAllText("$file.hold", "pid=$PID`nexpires=$future`n")
    [IO.File]::WriteAllText($file, $prefix + $exact)
    [QueueTrimTest]::Trim($file)
    Assert-QueueBytes ($prefix + $exact)
    [IO.File]::Move($file, $work)
    [IO.File]::WriteAllText($stage, 'partial')
    [QueueTrimTest]::Trim($file)
    Assert-QueueBytes ($prefix + $exact)
    foreach ($lease in @('', 'bad', "pid=$PID`nexpires=1`n", "pid=$PID`nexpires=999999999999999`n", "pid=2147483647`nexpires=$future`n")) {
        [IO.File]::WriteAllText("$file.hold", $lease)
        [IO.File]::WriteAllText($file, $prefix + $exact)
        [QueueTrimTest]::Trim($file)
        Assert-QueueBytes $exact
        if ([IO.File]::Exists("$file.hold")) { throw 'Invalid or abandoned lease survived' }
    }

    # Read/write sharing without DELETE must not turn an invalid lease into backpressure.
    foreach ($lease in @('', "pid=$PID`nexpires=1`n")) {
        [IO.File]::WriteAllText("$file.hold", $lease)
        $reader = [IO.File]::Open("$file.hold", [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try {
            [IO.File]::WriteAllText($file, $prefix + $exact)
            [QueueTrimTest]::Trim($file)
            Assert-QueueBytes $exact
            if (-not [IO.File]::Exists("$file.hold")) { throw 'DELETE was not blocked' }
        } finally { $reader.Dispose() }
    }
    [IO.File]::Delete("$file.hold")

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
    [IO.File]::Delete($file)
    foreach ($kind in 'directory','junction','file','hardlink') { Test-OccupiedQueue $kind }
    Write-Output 'C# queue trim OK'
} finally {
    foreach ($path in @($file, $work, $stage, "$file.hold")) {
        if ([IO.File]::Exists($path)) {
            [IO.File]::SetAttributes($path, [IO.FileAttributes]::Normal)
            [IO.File]::Delete($path)
        }
    }
    $dir.Delete()
}
