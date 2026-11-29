# Builds app\HideoutHopper.cs into dist\HideoutHopper.exe
# Needs only the .NET Framework 4.x compiler that ships with Windows
# (or Visual Studio's Roslyn compiler if installed - preferred, newer C#).
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src  = Join-Path $PSScriptRoot 'HideoutHopper.cs'
$out  = Join-Path $root 'dist\HideoutHopper.exe'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

$csc = Get-ChildItem "${env:ProgramFiles}\Microsoft Visual Studio" -Recurse -Filter csc.exe -ErrorAction SilentlyContinue |
       Where-Object FullName -like '*Roslyn*' | Select-Object -First 1 -ExpandProperty FullName
$refDir = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
if (-not $csc -or -not (Test-Path $refDir)) {
    $csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"   # built into Windows
    $refDir = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
}

$refs = 'mscorlib.dll','System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll' |
        ForEach-Object { "/reference:$(Join-Path $refDir $_)" }

& $csc /nologo /noconfig /nostdlib+ /target:winexe /optimize+ /platform:anycpu "/out:$out" @refs $src
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Get-Item $out | Select-Object FullName, Length
