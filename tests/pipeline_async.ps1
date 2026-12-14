$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$outFile = Join-Path ([IO.Path]::GetTempPath()) ('ff-pipeline-' + [guid]::NewGuid().ToString('N') + '.exe')
$sources = @(Get-ChildItem -LiteralPath (Join-Path $repo 'src') -Filter '*.cs' -Recurse -File | ForEach-Object { $_.FullName })
$sources += (Join-Path $PSScriptRoot 't_release.cs'), (Join-Path $PSScriptRoot 'pipeline_async.cs')
$refs = @("/r:$wpf\PresentationFramework.dll", "/r:$wpf\PresentationCore.dll", "/r:$wpf\WindowsBase.dll",
          '/r:System.Xaml.dll', '/r:System.Web.Extensions.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Core.dll')
try {
    & $csc /nologo /codepage:65001 /langversion:5 /target:exe /main:FireflyPet.PipelineTest "/out:$outFile" @refs @sources
    if ($LASTEXITCODE -ne 0) { throw 'Pipeline test compilation failed' }
    & $outFile
    if ($LASTEXITCODE -ne 0) { throw 'Pipeline test failed' }
} finally {
    if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile }
}
