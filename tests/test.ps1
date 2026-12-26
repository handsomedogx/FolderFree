$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
$csc = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\Roslyn\csc.exe' | Select-Object -First 1
if (-not $csc) { throw "Visual Studio Roslyn compiler was not found" }
$run = Join-Path $PSScriptRoot ("runs\" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$exe = Join-Path $run 'Check.exe'
& $csc /nologo /langversion:7.3 /platform:x64 /codepage:65001 "/out:$exe" (Join-Path $PSScriptRoot '..\Scanner.cs') (Join-Path $PSScriptRoot 'Check.cs')
if ($LASTEXITCODE) { throw 'Build failed' }
Push-Location -LiteralPath $run
try {
    & $exe
    if ($LASTEXITCODE) { throw "Test failed ($LASTEXITCODE)" }
} finally { Pop-Location }
