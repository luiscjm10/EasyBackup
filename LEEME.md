# EasyBackup

Copia carpetas a un disco externo, sola y en segundo plano. Para Windows 10 y 11. No hay que instalar nada más.

## Instalación

1. Inicie sesión con la cuenta de Windows de la persona de contabilidad.
2. Ejecute `Instalar-EasyBackup.exe` y acepte el permiso de administrador.
   Si Windows muestra "Windows protegió su PC", pulse **Más información → Ejecutar de todas formas** (no está firmado).
3. Queda en `C:\Program Files\EasyBackup`, con acceso directo en el escritorio y en el menú Inicio. Se abre al terminar y desde entonces arranca con Windows.
4. En **Tareas → Nueva tarea**, elija las carpetas, el destino en el disco externo y cuándo copiar.

Para **actualizar**, ejecute el instalador nuevo encima: las tareas se conservan.
Para **desinstalar**: Configuración de Windows → Aplicaciones → EasyBackup. No borra las copias ni la configuración.

Al cerrar la ventana queda funcionando junto al reloj (puede estar dentro de la flecha `^`). Para detenerlo: clic derecho → **Salir**.

## Omitir subcarpetas

Al crear o editar una tarea, despliegue la carpeta y **desmarque** lo que no quiera copiar. Las carpetas nuevas se copian solas. Desmarcar no borra lo que ya estaba copiado. Si cambia el nombre de una carpeta omitida, vuelve a copiarse.

Mientras copia, el icono junto al reloj muestra un círculo verde con flechas que giran; al pasar el mouse dice qué tarea está copiando.

## Si se va la luz o se reinicia el PC

Cada archivo se escribe primero en un temporal, se verifica y solo entonces reemplaza la copia, así que la copia anterior no queda a medias. Al volver a encender, la tarea que quedó pendiente continúa sola (si no está pausada) y los temporales sobrantes se borran. Las copias a «otro disco» no se reanudan: hay que repetirlas. Si el disco externo se apaga a mitad de una escritura, puede dañarse su propio sistema de archivos; use NTFS y revise el disco si Windows lo pide.

## Versiones anteriores

En **Ajustes** vienen 3 versiones y 7 días: se guardan **todas** las versiones de los últimos 7 días y, pasado ese plazo, quedan las 3 más recientes de cada archivo.

**Si pone 0 en los días**, solo quedan las 3 más recientes. La limpieza ocurre en cada copia de la tarea.

Guardar muchas veces un archivo grande ocupa mucho espacio durante esos días; baje el número si el disco se llena.

## Vaciar _Borrados

Por defecto lo que está en `_Borrados` no se elimina nunca. Si en **Ajustes** pone un número de días en «Borrar de _Borrados», lo que lleve más tiempo allí se elimina **definitivamente**, con sus versiones, en la siguiente copia. El plazo cuenta desde que la app lo movió a `_Borrados`, y lo anota en `_Borrados.fechas.txt`; lo que ya estaba allí antes de la versión 1.1 empieza a contar desde la primera copia con ella.

## Renombrar y mover carpetas

Si renombra o mueve archivos o carpetas, la app compara su contenido con las copias cuyo original ya no está y **mueve la copia** en el disco en lugar de duplicarla (con sus versiones anteriores). Si además editó el archivo, se copia como nuevo y la copia antigua se conserva. No limpia duplicados que ya existieran.

## Copiar, pausar

**Copiar ahora** muestra primero cuántos archivos y cuánto pesa lo que se va a copiar, y pide confirmación. **Pausar** detiene la copia en curso y las automáticas; al **Reanudar** continúa con lo que faltaba.

## Configuración sugerida

| Tarea | Carpetas | Modo |
|---|---|---|
| Documentos | Excel, Word, PDF | Automático |
| World Office | la carpeta donde World Office deja sus backups | Programado, diario, después de que se generan |

El modo automático copia unos 10 segundos después de que un archivo deja de cambiar, y revisa todo cada 30 minutos.

## Cambiar o sumar discos

- **Disco nuevo que reemplaza al anterior:** en **Tareas**, seleccione una o varias (Ctrl o Mayús) → **Cambiar disco…**
- **Una copia aparte, una sola vez:** en **Inicio → Copiar ahora en otro disco…** La tarea sigue con su disco habitual.

El disco se reconoce por su número de volumen, aunque cambie la letra. **Si lo formatea, para la app es un disco nuevo:** use "Cambiar disco…".

## Recuperar un archivo

No hace falta la app. En el disco externo:

```
<destino>\<tarea>\<carpeta>\...                lo que hay hoy en el PC
<destino>\<tarea>\_Borrados\<carpeta>\...      lo que se borró en el PC
<destino>\<tarea>\_Versiones\<carpeta>\...     versiones anteriores, con fecha y hora en el nombre
```

`balance~20261222-180903-246.xlsx` es la versión que se reemplazó el 22/12/2026 a las 18:09.

**Copie** el archivo al PC y ábralo desde allí, sin trabajar directamente sobre el disco de respaldo.

## Lo que hay que saber

- Un Excel o Word **abierto** no se copia: queda "Pendiente" y se copia al cerrarlo.
- La base de datos de World Office en uso **no** se respalda. Se respaldan los backups que genera World Office.
- La app solo funciona con la sesión de Windows iniciada.
- Lo que se borra en el PC pasa a `_Borrados` en la siguiente copia y se queda allí. `_Versiones` solo aparece cuando se modifica un archivo ya copiado. Ambas crecen: alguien debe vaciarlas de vez en cuando.
- Se omiten los archivos `~$…`, `*.tmp`, `Thumbs.db` y `desktop.ini`.
- La comparación es por tamaño y fecha. Cada archivo copiado se verifica leyéndolo de nuevo (Windows puede responder desde memoria, no necesariamente desde el disco).
- Conviene alternar dos discos y guardar uno fuera de la oficina: un disco siempre conectado puede perderse por virus, robo o una descarga eléctrica.
- Configuración e historial: `%APPDATA%\EasyBackup`.

## Comprobar en el PC de contabilidad

1. Reinicie y confirme que aparece el icono junto al reloj.
2. Desconecte el disco, modifique un archivo, vuelva a conectarlo y confirme que se copia.
3. Recupere un Excel desde el disco y ábralo.
4. Restaure un backup de World Office **en un entorno de prueba**, nunca sobre los datos reales.

## Compilar (solo si se cambia el código)

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1 -Pruebas
```

## Créditos

Desarrollado por **luiscjm10** — <https://github.com/luiscjm10>
