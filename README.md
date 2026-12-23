# EasyBackup

Copias de seguridad automáticas para Windows 10 y 11: elige carpetas, un disco de destino, y la app las copia en segundo plano.

## Descargar

**[Descargar la última versión](https://github.com/luiscjm10/EasyBackup/releases/latest/download/Instalar-EasyBackup.exe)** · [Todas las versiones](https://github.com/luiscjm10/EasyBackup/releases)

El instalador no está firmado, así que Windows puede mostrar un aviso de SmartScreen la primera vez.

## Qué hace

- Copia manual, programada o automática al detectar cambios.
- Copia solo lo nuevo o modificado, y verifica cada archivo con SHA-256.
- Árbol de carpetas para omitir las que no quieras copiar.
- Lo borrado en el PC se guarda en `_Borrados`; las versiones anteriores, en `_Versiones`. Si quieres, `_Borrados` se vacía solo pasado el plazo que elijas.
- Si renombras o mueves carpetas, reubica las copias en lugar de duplicarlas.
- Reconoce el disco aunque cambie de letra.
- Reanuda las copias pendientes después de un apagón o un reinicio.
- Arranca con Windows y muestra un icono junto al reloj, que gira mientras copia.

Las copias son archivos normales: se abren desde el Explorador, sin necesitar la app.

## Instalación y uso

La [guía de uso](LEEME.md) explica cómo instalar, configurar y recuperar archivos, y los límites de la app.

## Compilar

No hace falta instalar herramientas: usa el compilador de C# incluido en Windows (.NET Framework 4).

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

El instalador queda en `bin\Instalar-EasyBackup.exe`.

Para ejecutar las pruebas:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Pruebas
```

## Publicar una versión

1. Cambia el número en `src/App.cs` e `instalador/Instalador.cs`.
2. Sube los cambios y crea la etiqueta, por ejemplo para la 1.1:

```powershell
git tag v1.1
```

```powershell
git push origin v1.1
```

GitHub compila, pasa las pruebas y publica el instalador en Releases.

## Créditos

Desarrollado por [luiscjm10](https://github.com/luiscjm10).

## Licencia

[MIT](LICENSE): puedes usar, modificar y distribuir el código conservando el aviso de autor. Se entrega sin garantía.
