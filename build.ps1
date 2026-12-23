# Compila con el csc.exe que trae Windows (C# 5). No requiere instalar nada.
param([switch]$Pruebas, [string]$Salida)
$ErrorActionPreference = 'Stop'
$raiz = $PSScriptRoot
$net = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc = "$net\csc.exe"
# En bin queda solo el instalador; la app suelta y las pruebas van a obj.
$obj = Join-Path $raiz 'obj'
if ($Salida) { $obj = $Salida } else { $Salida = Join-Path $raiz 'bin' }
New-Item -ItemType Directory -Force $Salida, $obj | Out-Null

$motor = 'Config.cs', 'Volumes.cs', 'BackupEngine.cs', 'Scheduler.cs' | ForEach-Object { Join-Path $raiz "src\$_" }
$comun = '/nologo', '/codepage:65001', '/warn:4', '/optimize+', '/r:System.Web.Extensions.dll'

if ($Pruebas) {
    & $csc @comun /target:exe "/out:$obj\Pruebas.exe" @motor (Join-Path $raiz 'tests\Tests.cs')
    if ($LASTEXITCODE -ne 0) { exit 1 }
    & "$obj\Pruebas.exe"
    exit $LASTEXITCODE
}

$interfaz = @(
    "/r:$net\WPF\PresentationFramework.dll", "/r:$net\WPF\PresentationCore.dll", "/r:$net\WPF\WindowsBase.dll",
    '/r:System.Xaml.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll'
)
$recursos = Get-ChildItem (Join-Path $raiz 'ui') -Filter *.xaml | ForEach-Object { "/resource:$($_.FullName),$($_.Name)" }
$app = 'App.cs', 'MainWindow.cs', 'FolderTree.cs' | ForEach-Object { Join-Path $raiz "src\$_" }

& $csc @comun @interfaz @recursos /target:winexe /platform:anycpu "/win32manifest:$raiz\src\app.manifest" "/win32icon:$raiz\src\app.ico" "/resource:$raiz\src\app.ico,app.ico" "/out:$obj\EasyBackup.exe" @motor @app
if ($LASTEXITCODE -ne 0) { exit 1 }
"Compilado: $obj\EasyBackup.exe"

# Instalador: lleva dentro la app y la guia.
& $csc @comun /target:winexe /platform:anycpu "/win32manifest:$raiz\instalador\instalador.manifest" "/win32icon:$raiz\src\app.ico" /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll "/resource:$obj\EasyBackup.exe,EasyBackup.exe" "/resource:$raiz\LEEME.md,LEEME.md" "/out:$salida\Instalar-EasyBackup.exe" (Join-Path $raiz 'instalador\Instalador.cs')
if ($LASTEXITCODE -ne 0) { exit 1 }
"Compilado: $salida\Instalar-EasyBackup.exe"
