param([switch] $Test)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework csc.exe
$build = Join-Path $PSScriptRoot build
$null = New-Item -Type Directory -Force -Path $build
$options = @('/nologo', '/codepage:65001', '/optimize+', '/platform:x64', '/win32manifest:src\app.manifest', '/warn:4')
foreach ($name in 'System','System.Core','System.Drawing','System.Windows.Forms','System.Security','System.Net.Http','System.Web.Extensions','System.Xaml','System.Xml') {
    $options += "/r:$framework\$name.dll"
}
foreach ($name in 'WindowsBase','PresentationCore','PresentationFramework','UIAutomationClient','UIAutomationTypes') {
    $options += "/r:$framework\WPF\$name.dll"
}
foreach ($view in Get-ChildItem -Path .\src\*.xaml) {
    $options += "/resource:$($view.FullName),$($view.Name)"
}
& $compiler /nologo /target:exe /r:System.Drawing.dll /out:build\MakeIcon.exe .\MakeIcon.cs
if ($LASTEXITCODE) { throw 'Icon compiler failed' }
& .\build\MakeIcon.exe
if ($LASTEXITCODE) { throw 'Icon generation failed' }
$options += '/win32icon:build\QingYi.ico'
$exe = Join-Path $PSScriptRoot (([char]0x8F7B).ToString() + [char]0x8BD1 + '.exe')
if ($Test) {
    & $compiler @options /target:exe /main:QingYi.Checks /out:build\Checks.exe .\src\*.cs .\tests\*.cs
    if ($LASTEXITCODE) { throw 'Test compilation failed' }
    & .\build\Checks.exe
    if ($LASTEXITCODE) { throw 'Tests failed' }
} else {
    & $compiler @options /target:winexe /main:QingYi.Program "/out:$exe" .\src\*.cs
    if ($LASTEXITCODE) { throw 'Compilation failed' }
    Get-Item -LiteralPath $exe | Select-Object FullName,Length,LastWriteTime
}
