$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$outFile = Join-Path ([IO.Path]::GetTempPath()) ('ff-ui-' + [guid]::NewGuid().ToString('N') + '.exe')
$sources = @(Get-ChildItem -LiteralPath (Join-Path $repo 'src') -Filter '*.cs' -Recurse -File | ForEach-Object { $_.FullName })
try {
    & $csc /nologo /codepage:65001 /target:exe /main:FireflyPet.PetWindow "/out:$outFile" "/r:$wpf\PresentationFramework.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\WindowsBase.dll" /r:System.Xaml.dll /r:System.Web.Extensions.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Core.dll @sources (Join-Path $PSScriptRoot 't_release.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Failed to compile test' }
    & $outFile (Join-Path $repo "plugins/firefly-pet/bin/assets")
    if ($LASTEXITCODE -ne 0) { throw 'Failed to run test' }
} finally {
    if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile }
}
