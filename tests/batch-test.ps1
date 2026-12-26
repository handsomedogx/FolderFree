param([string]$SourcePath = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
$csc = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\Roslyn\csc.exe' | Select-Object -First 1
if (-not $csc) { throw 'Visual Studio C# compiler not found' }
$run = Join-Path $PSScriptRoot ("runs\" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$fixture = Join-Path $run 'BatchFixture.exe'
$check = Join-Path $run 'BatchCheck.exe'
& $csc /nologo /langversion:7.3 /codepage:65001 /platform:x64 /target:exe "/out:$fixture" /r:System.Windows.Forms.dll /r:System.Drawing.dll (Join-Path $PSScriptRoot 'BatchFixture.cs')
if ($LASTEXITCODE) { throw 'Fixture build failed' }
$files = 'Scanner.cs', 'Processes.cs', 'Recycle.cs', 'ReleaseBatch.cs' | ForEach-Object { Join-Path $SourcePath $_ }
& $csc /nologo /langversion:7.3 /codepage:65001 /platform:x64 /target:exe "/out:$check" (Join-Path $PSScriptRoot 'BatchCheck.cs') $files
if ($LASTEXITCODE) { throw 'Test build failed' }
& $check
if ($LASTEXITCODE) { throw "Batch test failed ($LASTEXITCODE)" }
