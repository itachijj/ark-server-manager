# ITA Dino Manager Beta 2.6.1

Beta 2.6.1 conserva las mejoras de teletransporte de jugadores de 2.5.5 y amplía el catálogo a 1603 entradas. Añade 164 chibis, 66 trofeos, 135 piezas de estructura, recetas vanilla, semillas, huevos, kibble, 25 objetos de evento, dos vehículos de inventario, 13 objetos ocultos solo de administración y otros consumibles; también incluye ilustraciones originales de categoría para los objetos sin miniatura individual. El catálogo contiene 344 estructuras documentadas. Se excluyeron los mods y los objetos que la wiki marca como eliminados o no disponibles ni con trucos; se añadieron 13 objetos ocultos accesibles con comandos, separados y advertidos para uso administrativo. Mek y Exo-Mek aparecen en Comandos de dinos, y Hoversail y Hover Skiff como objetos entregables. La Cryopod aparece vacía; objetos de Genesis, Scorched Earth y Extinction requieren que el servidor tenga disponible su DLC.

La versión también incluye **Comandos de dinos**, con búsqueda en 543 criaturas/variantes oficiales, nivel ajustable y copia de `SpawnDino` o `GMSummon`. ARK decide aleatoriamente el sexo del dino con comandos normales; marcar «Quiero hembra» no lo fuerza. La consulta automática de jugadores/chat ya no desactiva los botones de acciones durante su lectura; el cliente RCON sigue serializando las solicitudes mientras atiende una consulta.

Herramienta independiente para administrar servidores ASE/ASA por RCON. No está afiliada con Studio Wildcard. El logo ITA y el arte de dinosaurios de la interfaz son recursos originales para este proyecto.

La pantalla **IDs de personaje** permite importar el RAR de cualquier mundo. Lee solo los `.arkprofile` y guarda los IDs separados por servidor y mapa; puedes cambiar o escribir el nombre del mundo si no se detecta en el archivo. También permite crear, editar y limpiar IDs manualmente. Un RAR con varios mapas debe separar los perfiles por carpeta para que la app pueda asociarlos con seguridad. Un ID importado es un dato del perfil guardado, no prueba por sí solo que siga siendo el personaje actual. Para entregar, el ID debe confirmarse para el jugador conectado; la confirmación se descarta al reconectar. La página **Entregar ítem** permite mover personas entre los paneles **Personas disponibles** y **Recibirán el ítem**, escoger objeto, cantidad y calidad, y revisar comandos antes de confirmar.

**SaveWorld** se envía una vez sin cuadro de confirmación. El estado aparece verde solo cuando RCON contesta `World Saved`; si no, queda como no confirmado. La consulta de jugadores corre de forma asíncrona, sin desactivar la interfaz. En **Rápidos** puedes cambiar la hora del mundo a amanecer, mediodía o medianoche, o escribir una hora `HH:mm:ss`. La consola sugiere comandos conocidos mientras escribes; selecciona una sugerencia con clic o Enter y vuelve a pulsar Enter para enviarla.

Para compilar, ejecuta `ACTUALIZAR-TODO.cmd` en Windows con .NET SDK 10 e Inno Setup. Publica en `publicacion-beta261-catalogo-20261116` y genera `instalador/salida/ITA-Dino-Manager-Beta-2.6.1-Setup.exe`.
# ITA Dino Manager — Beta RCON, fase 2

Windows x64, **C# / .NET 10 + Avalonia UI 11.3.23**. Usa arte de dinosaurios y marca ITA del proyecto; mantiene compatibilidad RCON con ASE/ASA. No modifica los prototipos ArkControl de Python.

## Abrir y conectar

1. Abre **Beta.exe**; no requiere Python ni instalar .NET. No está firmado digitalmente.
2. En **Perfiles**, introduce nombre, edición ASE/ASA, host/IP, puerto **TCP RCON** y contraseña RCON del administrador.
3. Opcionalmente marca **Recordar contraseña en este equipo (Windows DPAPI)**. Sin marcarla, solo permanece en memoria hasta cerrar.
4. Guarda y pulsa **Conectar**. Guardar, seleccionar un perfil o abrir la aplicación nunca conecta automáticamente.
5. La etiqueta cambia a **RCON listo** después de autenticar (las conexiones TCP se renuevan por consulta). Para cambiar de perfil, desconecta primero. Tras un error, pulsa Conectar para reconectar manualmente.

Consulta [RCON.md](RCON.md) para habilitar el servicio. RCON transmite sin cifrado: usa una red de confianza o VPN. DPAPI protege el secreto en disco, no el tráfico.

## Entregar a un jugador

La lista se obtiene mediante `ListPlayers`, al conectar y cada 10 segundos. Selecciona por nombre e **ID de cuenta exacto** (Steam/EOS); también puedes buscar el ID interno una vez verificado. Formatos desconocidos producen un aviso, no jugadores inventados.

Pulsa **Verificar ID** para revisar el ID guardado/importado y confirmar que corresponde al personaje actual conectado. También puedes editar el ID manualmente desde **IDs de personaje**. **No uses SteamID/EOS ni el número de fila como ID del personaje.** La confirmación dura solo durante la sesión actual.

En **Entregar ítem**, selecciona jugador e ítem. Busca por nombre inglés, código de clase, Blueprint path o `huevo`/`egg`. Configura cantidad, calidad cuando corresponda y objeto/plano cuando el catálogo lo admita. Pulsa **Revisar entrega real…**, comprueba servidor/destino/comando y confirma **Enviar UNA vez**. Antes de enviar, se vuelve a consultar la lista: si el jugador salió o cambió la identidad vinculada, se cancela.

Se usa `GiveItemToPlayer` con ruta completa y comillas. Solo para ASE puede usarse `GiveItemNumToPlayer` cuando existe un ID numérico documentado. No se reutilizan números ASE en ASA. Límites de la app: cantidad 1–10000, calidad 0–100; no garantizan que el servidor conceda cualquier valor.

## Catálogo

Versión **2026-11-16.6**: **1603 entradas** basadas en identificadores técnicos publicados por ARK Official Community Wiki. Incluye 164 chibis, 66 trofeos, 25 objetos de evento, dos vehículos entregables como objetos y 13 objetos ocultos marcados para uso administrativo. La presencia en el catálogo no garantiza que un objeto esté disponible en cada mapa, edición, DLC o configuración del servidor. Véase [CATALOG.md](CATALOG.md) para fuentes, criterios y ampliación.

Los huevos no tienen calidad de equipo ni opción de plano. Algunos huevos fertilizados generados pueden tener salud cero; el campo calidad no controla nivel/genética y no se garantiza una cría viable.

## Consola, chat y administración

La consola muestra solo la salida RCON y el cuadro de comandos; la rueda recorre el historial sin saltar al final. En el panel inferior de Consola están los accesos rápidos: ListPlayers, SaveWorld, GetChat, GetGameLog, cambios de hora, anuncios y cierre con confirmación.

Guardar mundo se envía una vez sin ventana de confirmación. La consola sigue las respuestas nuevas si estás al final; al subir con la rueda, conserva tu posición. Anuncios, cierre de servidor, Kick/Ban, entregas y comandos libres requieren confirmación.

Al desconectar se limpian jugadores, chat, consola y selección. Los IDs importados/manuales siguen guardados por perfil y cuenta; la confirmación del personaje actual solo dura durante la sesión. Alertas muestra eventos locales; no es un registro completo del servidor. Mapa, hora y ping no consultados permanecen sin valor.

## Datos locales

Configuración: `%LOCALAPPDATA%\ArkManagerAvalonia\settings.json`. Secretos: subcarpeta `secrets`, archivos DPAPI **CurrentUser**, separados del JSON y asociados al perfil. Desmarcar Recordar o pulsar **Olvidar clave** elimina inmediatamente el secreto y vacía el campo; borrar el perfil también elimina su secreto.

Las claves no aparecen en JSON ni logs. Copiar los archivos a otro equipo/cuenta no permite trasladarlas; otros programas de tu misma cuenta pueden acceder a DPAPI. Los logs viven solo en memoria. Se conservan ajustes de la fase 1, pero no se importan perfiles Python. Usa una sola instancia al editar ajustes.

## Compilar

Requiere SDK .NET 10 y NuGet:

```powershell
dotnet build ArkManager.csproj -c Release
dotnet publish ArkManager.csproj -c Release -r win-x64 --self-contained true -o publish
```

`publish/Beta.exe` incluye runtime, bibliotecas nativas, imágenes y catálogo; nunca datos personales. El primer inicio puede tardar unos segundos al extraer bibliotecas.

Archivos: `MainWindow.cs` (layout), `RconUI.cs` (conexión/vistas), `DeliveryUI.cs` (entrega), `RconClient.cs` (transporte), `ArkDomain.cs` (parsing/comandos/catálogo), `Secrets.cs` (DPAPI), `State.cs` (JSON), `catalog.json` y `Assets/`.

## Validación

```powershell
Start-Process .\publish\Beta.exe -ArgumentList '--self-test' -Wait
Start-Process .\publish\Beta.exe -ArgumentList '--rcon-test' -Wait
Start-Process .\publish\Beta.exe -ArgumentList '--ui-rcon-test' -Wait
Start-Process .\publish\Beta.exe -ArgumentList '--ui-test','--data-dir=C:\Temp\ArkManagerUITest' -Wait
```

Los informes `*-test-result.txt` se escriben junto al ejecutable; requiere permiso de escritura. Usa datos de prueba con `--ui-test`. `--ui-rcon-test` siempre utiliza un perfil temporal aislado y servidor loopback, nunca tu perfil real.

Se probaron handshake/auth/rechazo, TCP fragmentado, respuestas multipaquete, UTF-8 dividido, respuestas vacías, marcador final/fallback, timeouts, ID/longitud incorrectos, EOF, cancelación, reconexión manual, solicitudes serializadas y ausencia de reenvíos. También GiveItem, parsing Steam/EOS, catálogo, DPAPI guardar/leer/borrar, persistencia, navegación/temas y confirmación UI: cancelar, enviar una vez y bloquear si el jugador salió.

Se revisaron visualmente dashboard y búsqueda/selección de huevos en Windows. **No se contactó ningún servidor ARK real durante el desarrollo.** El transporte se validó con simuladores locales; falta comprobar los comandos y configuración específicos de tu versión ASE/ASA.


## Beta 2.1 — compatibilidad RCON
Se eliminó el paquete auxiliar Source del modo ARK para evitar desconexiones en implementaciones que no lo admiten. Se tolera un preámbulo vacío de autenticación con ID neutral, manteniendo la validación estricta del ID de la respuesta final. Alertas identifica la operación y el motivo técnico del corte. Probado en loopback con consultas repetidas; pendiente confirmar el comportamiento en el servidor del usuario.


## Actualización RCON — conexiones aisladas (2026-11-11)

El transporte de consultas ARK ya no reutiliza el mismo TCP después de respuestas terminadas únicamente por silencio. Al siguiente comando abre y autentica un TCP nuevo sin reenviar el anterior. Evita alertas `ListPlayers` causadas por paquetes atrasados de otra consulta. **No confirma compatibilidad con un servidor real ni evita respuestas que lleguen incompletas en la misma consulta.** Los errores de ID/tipo siguen cerrando la sesión. `RconTests.cs` agrega pruebas de consultas repetidas y respuesta tardía; el simulador de UI ahora admite múltiples conexiones.

Para generar tu nuevo ejecutable en Windows, abre `COMPILAR-EN-WINDOWS.cmd` con el SDK de .NET 10 instalado. El `.exe` queda en `publicacion\Beta.exe`. Haz copia de la versión anterior y prueba primero `ListPlayers` sin ejecutar acciones administrativas.







