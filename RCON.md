# Configurar RCON y límites de protocolo

En el panel de alojamiento o `GameUserSettings.ini`, sección `[ServerSettings]`, configura:

```ini
[ServerSettings]
RCONEnabled=True
RCONPort=27020
ServerAdminPassword=TU_CLAVE_LOCAL
```

Sustituye el ejemplo por tu clave localmente. Reinicia el servidor según tu alojamiento y permite el puerto **TCP** desde tu equipo/VPN. No es el puerto del juego/query UDP. La app no modifica firewall ni archivos de servidor. El puerto inicial es editable: usa el realmente configurado.

`GetGameLog` puede necesitar `-servergamelog`; buffers y logs de tribu dependen de configuración. No todos los datos del juego están disponibles por RCON. Fuente: [Server configuration](https://ark.wiki.gg/wiki/Server_configuration).

ASA usa normalmente EOS IDs para cuentas; ASE usa Steam/ARK account IDs. `ListPlayers` se interpreta como `índice. nombre, IDCuenta`. El índice no es un ID interno. Los formatos desconocidos/duplicados se rechazan. Fuente: [Ark IDs](https://ark.wiki.gg/wiki/Server_configuration#Ark_IDs).

`GiveItemToPlayer <PlayerID> <BlueprintPath> <Quantity> <Quality> <ForceBlueprint>` y su alternativa numérica requieren el **ID interno de personaje**. La app valida el entero de 32 bits, cita la ruta y formatea la calidad con decimal invariante. `KickPlayer`/`BanPlayer` usan cuenta. Los comandos se envían sin el prefijo de consola de juego `cheat`. Fuente: [Console commands](https://ark.wiki.gg/wiki/Console_commands#GiveItemToPlayer).

Los IDs guardados se administran en **IDs de personaje**. La app los indexa por ID de cuenta y por perfil de servidor. Cuando un jugador conecta, puede mostrar el ID importado; para entregas se vuelve a confirmar manualmente que corresponda al personaje actual. No se envía ningún objeto mientras ese estado siga pendiente.

La pantalla **IDs de personaje** puede importar localmente el archivo RAR de `Saved\Ragnarok` y leer únicamente perfiles `.arkprofile`. El archivo debe llegar a la PC de la app mediante el método que prefieras; no requiere crear un recurso SMB. Los perfiles se asocian al servidor seleccionado y se buscan por SteamID/ID de cuenta exacto cuando aparece un jugador en `ListPlayers`. El `PlayerDataID` importado es un candidato guardado; RCON no confirma por sí solo que siga siendo el personaje actual. La verificación para una sesión requiere revisar/confirmar el ID, y al reconectar se debe confirmar de nuevo. Los IDs pueden editarse o limpiarse manualmente.

## Transporte

TCP asíncrono, enteros little-endian, tamaño/ID/tipo, cuerpo UTF-8 y terminadores nulos; auth tipo 3, respuesta tipo 2. Una solicitud activa por conexión, correlación por ID y rechazo de secuencias incorrectas. Timeout 12 segundos; cancelación y cierre del socket al desconectar. No hay reconexión/reenvío automático.

Desde Beta 2.1, el modo ARK no envía paquetes auxiliares tipo 0: solo autenticación y comandos. Tras la primera respuesta se agrupan paquetes hasta 500 ms de silencio y se etiqueta el resultado sin marcador final. **Al terminar cada consulta sin marcador, el cliente CIERRA el socket y autentica uno NUEVO antes del siguiente comando**. Así, una respuesta tardía de la consulta anterior no puede confundirse con la siguiente, manteniendo una sola solicitud en vuelo y sin repetir comandos. El estado «conectado» representa una sesión lógica habilitada; no garantiza que un socket TCP permanezca abierto entre consultas. El soporte de marcador Source queda como opción interna para pruebas o adaptadores que lo admitan expresamente. Una respuesta excepcionalmente tardía puede seguir truncándose: no se garantiza completitud ni que una respuesta vacía signifique éxito. Nunca se reenvía una acción para resolver la incertidumbre. Si la nueva autenticación falla, la sesión lógica se desconecta y muestra el error.

Límite de paquete 1 MiB y de respuesta 4 MiB. La vista recorta a 20000 caracteres por entrada y retiene 200 entradas en memoria. El sondeo de jugadores cada 10 segundos detecta caídas; el estado refleja lo último conocido. Chat/game log son lecturas manuales.

Referencias: [protocolo Source de Valve](https://developer.valvesoftware.com/wiki/Source_RCON_Protocol), [gorcon](https://github.com/gorcon/rcon/blob/master/rcon.go) y [cliente Source con fragmentación](https://github.com/conqp/rcon/blob/master/rcon/source/client.py). El cliente C# fue escrito para este proyecto.

