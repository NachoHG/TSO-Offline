# Diseño Técnico — Fase 2: Vecinos NPC Autónomos en Modo SoloOffline

> **Fase 2A — Auditoría y diseño técnico (sin cambios en `.cs` todavía)**
> - **Proyecto editable:** `C:\Proyectos\TSO-Offline\FreeSO` (rama `dev-offline`)
> - **Referencia de solo lectura:** `C:\Proyectos\TSO-Offline\Simitone` (comparte motor `FSO.SimAntics`)
> - **Datos del juego (intocables):** `C:\Proyectos\TSO-Offline\Archivos-Juego`
> - **Principio rector:** Implementación 100 % en C# (sin modificar archivos binarios `.iff`/BHAV) y controlada por `ArchiveConfiguration.IsSoloOffline` + `SoloOfflineConfig.EnableNpcNeighbors`, completamente reversible para preservar el multijugador privado.

---

## Resumen Ejecutivo

La arquitectura de `FreeSO` permite introducir vecinos NPC persistentes, autónomos y con relaciones reales con el jugador **sin crear conexiones TCP falsas**, **sin tocar archivos `.iff`/BHAV** y **sin romper las velocidades 1x/2x/3x ni la auto-pausa**:

1. **Identidad real en SQLite (`fsoarchive.db`)** bajo una cuenta de sistema dedicada (`__solo_npc_neighbors`) invisible en el login del usuario.
2. **Sesiones virtuales dentro de `LotContainer`** mediante un nuevo coordinador `LotNpcManager` que inyecta comandos deterministas (`Lot.ForwardCommand(...)`) sin incrementar `ClientCount` ni tocar `VMServerDriver.Clients`.
3. **Cerebro autónomo en C# (`NpcAutonomyBrain`)** que reutiliza la fórmula de motivos y curvas de `VMFindBestAction` + respaldo social/paseo (`GetPieMenu` / `VMNetGotoCmd`), protegido con snapshot/restore para evitar desincronizaciones.
4. **Reglas configurables en `SoloOfflineConfig`** según tipo de solar (`LotCategory`), horario del juego y privacidad (`admit_mode`), con guardado y cierre limpios del `.fsov`.

---

## A) Identidad y base de datos SQLite (`fsoarchive.db`)

### 1. Cuenta de sistema dedicada y aislamiento total en el login

En `TSOClient/FSO.Server/Servers/City/Handlers/ArchiveAvatarsHandler.cs`, la pantalla de selección de avatar del Modo Archive devuelve únicamente:

- `UserAvatars`: `da.Avatars.GetSummaryByUserId(session.UserId)` (el usuario humano, resuelto por `client_hash` en `TSOClient/FSO.Server/Servers/City/CityServer.cs:259`).
- `SharedAvatars`: `da.Avatars.GetSummaryByUserId(1)` (`GetSharedAvatars`, L40 — cuenta compartida del archivo con `user_id = 1`).
- `RecentAvatars`: filtrado sobre la unión de `UserAvatars` y `SharedAvatars` (L116).

**Decisión de diseño:**
- **NO** utilizar `user_id = 1` ni la cuenta del jugador.
- Crear un usuario de sistema dedicado en `fso_users` con:
  - `username = "__solo_npc_neighbors"`
  - `display_name = "Solo Offline Neighbors"`
  - `email = "npc@solo.local"`
  - `is_admin = 0`, `is_moderator = 0`, `is_banned = 0`, `is_verified = 1`, `shared_user = 0`
  - `register_date = Epoch.Now - 86400 * 30` (evita la bandera `VMTSOAvatarFlags.NewPlayer`, que se activa si `rage < 7` días en `LotContainer.StateFromDB`).
- Al no ser ni `session.UserId` ni `user_id = 1`, los NPCs **nunca aparecen** en la pantalla de selección de avatar al iniciar sesión ni en la lista de recientes.

### 2. Hallazgo crítico de compatibilidad SQLite al crear el usuario

- `SqlUsers.Create()` (`TSOClient/FSO.Server.Database/DA/Users/SqlUsers.cs:87`) usa sintaxis MySQL (`INSERT INTO fso_users SET ...`) que **`SqliteContext.CompatLayer`** (`TSOClient/FSO.Server.Database/DA/SqliteContext.cs`) **no traduce**.
- **Solución:** usar `da.ArchiveUsers.GetByClientHash("__solo_npc_neighbors")` y `da.ArchiveUsers.Create(ArchiveUser)` (`TSOClient/FSO.Server.Database/DA/ArchiveUsers/SqlArchiveUsers.cs:12–34`), que emplea SQL estándar `INSERT INTO fso_users (...) VALUES (...)` compatible con SQLite.

### 3. Triggers reales verificados en `fsoarchive.db`

Inspeccionando el esquema real de `TSOClient/tso.client/Content/ArchiveCities/Empty/data/fsoarchive.db`:

| Trigger | Estado en `fsoarchive.db` (SQLite) | Impacto en el diseño |
|---|---|---|
| `fso_avatars_BEFORE_INSERT` (límite de 3 avatares en `DatabaseScripts/changes/0001_3_max_avatars.sql`) | **NO existe en SQLite** | Una sola cuenta de sistema puede alojar 6–8 (o más) vecinos NPC sin errores. |
| `fso_avatars_BEFORE_UPDATE` (`NEW.budget < 0`) | **SÍ existe en SQLite** | Aborta cualquier transacción que deje saldo negativo. Los NPCs deben nacer con presupuesto holgado (`25 000–50 000`) y reponer saldo al entrar si cae por debajo de `5 000`. |
| `fso_roommates_BEFORE_INSERT` | SÍ existe | No asignar a los NPCs como roommates de múltiples solares. |

### 4. Catálogo inicial automático e idempotente (`SoloNpcSeeder`)

- **Punto de invocación:** `ToolRunServer.CommonInit()` (`TSOClient/FSO.Server/ToolRunServer.cs:131–160`), justo después de `EventGenerator.GenerateEvents` (L152), ejecutándose únicamente cuando `Config.Archive?.IsSoloOffline == true` y `Config.Archive.SoloOffline.EnableNpcNeighbors == true`.
- **Catálogo propuesto:** 8 vecinos variados (4 mujeres, 4 hombres, tonos de piel `0/1/2`, nombres únicos amigables, descripciones breves y perfiles de habilidades iniciales entre niveles 1–4).
- **Ropa y aspecto válidos sin IDs rotos:** resolver cabezas y cuerpos directamente desde `Content.Content` igual que `RegistrationHandler` (`TSOClient/FSO.Server/Servers/City/Handlers/RegistrationHandler.cs:47–64`):
  - Colecciones `ea_female_heads.col`, `ea_female.col`, `ea_male_heads.col`, `ea_male.col` vía `Content.AvatarPurchasables.Get(x.PurchasableOutfitId).OutfitID`.
  - Trajes por defecto verificados:
    - Hombre: `body_swimwear = 0x5470000000D`, `body_sleepwear = 0x5440000000D`.
    - Mujer: `body_swimwear = 0x620000000D`, `body_sleepwear = 0x5150000000D`.
  - Insertar las 3 filas correspondientes en `fso_outfits` mediante `da.Outfits.Create(...)` (`DefaultDaywear`, `DefaultSleepwear`, `DefaultSwimwear`).
- **Hallazgo crítico de `SqlAvatars.Create()` (`TSOClient/FSO.Server.Database/DA/Avatars/SqlAvatars.cs:64–88`):**
  - `Create()` inserta `motive_data = new byte[32]` (todo ceros) y omite las columnas `skill_*` y `skilllock`.
  - Por tanto, justo después de `da.Avatars.Create(newAvatar)`, el seeder debe llamar a `da.Avatars.UpdateAvatarLotSave(newId, initialState)` para inicializar:
    - `motive_data` saludable (`70–90` en necesidades principales, `SleepState = 0`), codificado en big-endian `short[16]` igual que `LotContainer.StateToDb()`.
    - `skill_*` iniciales (`100–400`, es decir niveles 1–4) y `skilllock = 20`.
- **Idempotencia y colisiones:**
  - Comprobar primero `da.Avatars.GetByUserId(systemUserId)` para no duplicar NPCs en arranques posteriores.
  - Verificar `da.Avatars.SearchExact(shardId, name, 1)` antes de insertar para respetar la restricción `UNIQUE (shard_id, name)` tanto en guardados `Empty` como en `FreeSO Archive`.

### 5. Compatibilidad nativa con perfiles, relaciones y tareas

- **Perfiles y amistades:** Al ser filas reales en `fso_avatars`, `ServerAvatarProvider` (`TSOClient/FSO.Server/DataService/Providers/ServerAvatarProvider.cs`) sirve automáticamente su Person Page, bio, aspecto, habilidades y relaciones bidireccionales (`fso_relationships`, `RelationshipProvider`). Las amistades del jugador con estos vecinos son reales y persistentes.
- **Limpieza automática (`PruneDatabaseTask`):** `TSOClient/FSO.Server/Servers/Tasks/Domain/PruneDatabaseTask.cs` solo purga tickets expirados, registros de visitas antiguos y transacciones de más de 30 días; nunca borra `fso_users`, `fso_avatars` ni `fso_relationships`.

---

## B) Entrada y salida de un solar sin conexión TCP real

### 1. Por qué NO usar `LotContainer.AvatarJoin()` ni `VMServerDriver.ConnectClient()`

- `LotContainer.AvatarJoin()` (`TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs:2080`) incrementa `ClientCount++`, crea un `VMNetClient`, lo inserta en `VMServerDriver.Clients` (`TSOClient/tso.simantics/NetPlay/Drivers/VMServerDriver.cs:122`) y registra visitas/claims.
- `LotContainer.UpdateSoloOfflineState()` (`LotContainer.cs:141–153`) solo habilita velocidades `1x/2x/3x` y desactiva timeouts si **`ClientCount <= 1`**.
- `LotContainer.Run()` (`LotContainer.cs:1326, 1485–1500`) decide el cierre automático del solar 20 s después de que `ClientCount == 0`.
- `VMServerDriver.HandleClients()` (`VMServerDriver.cs:525–570`) procesa kicks de inactividad y paquetes TCP exclusivamente sobre `Clients`.

Si se registrara un NPC en `Clients` o se tocara `ClientCount`, el servidor creería que hay 2 humanos, **desactivaría las velocidades 1x/2x/3x** e impediría que el solar se cierre cuando el jugador humano salga.

### 2. Arquitectura propuesta: `LotNpcManager` ("sesión virtual" en servidor)

Se introduce la clase `LotNpcManager` gestionada directamente por `LotContainer` (sin socket TCP, sin fila en `fso_avatar_claims` y sin modificar `ClientCount` ni `VMServerDriver.Clients`).

#### Flujo de entrada (`TrySpawnNpc`)
1. En hilo en segundo plano (`Host.InBackground`), consulta los avatares del `user_id` de sistema (`__solo_npc_neighbors`) que no estén ya en el solar y no tengan claim activo (`da.AvatarClaims.GetByAvatarID(id) == null`).
2. Carga `DbAvatar`, `User`, `Relationships`, `JobLevels`, `Roommates` e `Ignored` desde SQLite. Si `avatar.budget < 5000`, repone su presupuesto en BD para evitar fallos del trigger `fso_avatars_BEFORE_UPDATE`.
3. Construye `VMNetAvatarPersistState` reutilizando `LotContainer.StateFromDB(...)` (`LotContainer.cs:2290`).
4. Sanitiza el estado del visitante NPC:
   - `state.Permissions = VMTSOAvatarPermissions.Visitor;`
   - `state.AvatarFlags &= ~(VMTSOAvatarFlags.CanBeRoommate | VMTSOAvatarFlags.Debug | VMTSOAvatarFlags.Mayor);` (evita solicitudes accidentales de compañero de piso, privilegios debug o alcalde).
   - Ajusta motivos mínimos de llegada (`>= 40` en necesidades principales y `SleepState = 0`) para que no entren exhaustos ni se desmayen nada más llegar.
5. Encola en `LotThreadActions` el envío determinista:
   ```csharp
   Lot.ForwardCommand(new VMNetSimJoinCmd
   {
       ActorUID = avatarId,
       AvatarState = state
   });
   ```
6. Como `ForwardCommand` deja `FromNet = false`, `VMNetSimJoinCmd.Verify()` devuelve `true` de inmediato. `VMNetSimJoinCmd.Execute()` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetSimJoinCmd.cs`):
   - Crea un `VMAvatar` (`TEMPLATE_PERSON = 0x7FD96B54`) junto al buzón.
   - Lo registra en `VMContext.ObjectQueries.AvatarsByPersist`.
   - Emite `VMChatEventType.Join`.
   - Lo replica automáticamente al cliente humano mediante `FSOVMTickBroadcast` (y queda incluido en cualquier sincronización posterior vía `VMServerDriver.PrepareSync` → `VM.Save()`).

#### Flujo de salida limpia (`RequestNpcLeave`)
1. Cuando termina la duración de visita, el NPC se queda sin energía, el jugador lo despide o el solar se queda sin humanos, `LotNpcManager` envía:
   ```csharp
   Lot.ForwardCommand(new VMNetSimLeaveCmd
   {
       ActorUID = npcId
   });
   ```
2. `VMNetSimLeaveCmd.Execute()` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetSimLeaveCmd.cs:10–19`) invoca `sim.UserLeaveLot()` (`TSOClient/tso.simantics/Entities/VMAvatar.cs:655–693`), que cancela su cola, ejecuta `LEAVE_LOT_TREE = 8373` (camina hacia la acera/buzón y abandona el solar) y garantiza el borrado como máximo en `FORCE_DELETE_TIMEOUT = 1800` ticks (60 s).
3. El bucle `LotContainer.Run()` (`LotContainer.cs:1405–1416`) ya detecta `KillTimeout == 1` y ejecuta `SaveAvatars(killedThisTick, true)`, guardando automáticamente relaciones y habilidades actualizadas en SQLite.

#### Puntos críticos de integración en `LotContainer`
- **Spectator Mode (hallazgo crítico):** `VMNetSimJoinCmd.Execute()` quita la bandera `VMTSOAvatarFlags.Spectator` de todos los avatares existentes si entra un avatar sin `Spectator`. Por ello:
  - `LotNpcManager` **nunca** debe invocar `TrySpawnNpc` cuando `IsSpectatorMode == true`.
  - Exponer `OnLotReloaded()` para reiniciar su estado interno si `TransitionToSpectatorMode()` o `TransitionFromSpectatorMode()` (`LotContainer.cs:1685–1770`) recargan el `VM` y ejecutan `VMServerDriver.RejoinClients()`.
- **Free Roam (`LotContainer.TickFreeRoam`, L1825):** omitir avatares gestionados por `LotNpcManager` para impedir que un NPC dispare `VMNetBeginFreeRoamCmd`.
- **Expulsión / kick manual:** si el jugador expulsa a un NPC (p. ej. `/kick` o interacción futura), interceptar en `DropAvatar` / `LotNpcManager` para enviar `VMNetSimLeaveCmd` en lugar de ignorarlo por no existir en `VMServerDriver.Clients`.

---

## C) Cerebro autónomo (`VMFindBestAction` + necesidades)

### 1. Estado actual en `FreeSO` y referencia de `Simitone`

- `VMFindBestAction` (`TSOClient/tso.simantics/Primitives/VMFindBestAction.cs:46–354`) ya está implementado en `FreeSO` (compartido con el motor `FSO.SimAntics` de `Simitone`).
- Infraestructura ya presente y cargada en modo TSO:
  - `VMObjectQueries.WithAutonomy` (`TSOClient/tso.simantics/Model/VMObjectQueries.cs:18, 201–204`) mantiene indexados todos los objetos con `TTAB.AutoInteractions.Length > 0`.
  - `TTAB.InitAutoInteractions()` (`TSOClient/tso.files/Formats/IFF/Chunks/TTAB.cs:155–162`) filtra interacciones con `EffectRangeDelta != 0`.
  - `WorldGlobalProvider.InitCurves()` carga `InteractionScore` (`STR 501`) y `HappyWeight` (`STR 502`) desde `global.iff`.
  - `TTAB.VisitorAttenuationValues` define la atenuación por distancia para visitantes.
- **Por qué no se mueven solos hoy en TSO:** el árbol BHAV `Main` de `TEMPLATE_PERSON` (`0x7FD96B54`) solo espera acciones encoladas por el jugador y nunca invoca el opcode 65 (`find_best_action`). Por su parte, `VM.FreeWillEnabled` (`TSOClient/tso.simantics/VM.cs:73`) solo controla a la familia TS1 dentro de `VMFindBestAction`.

### 2. Diseño de `NpcAutonomyBrain` (100 % en C#, sin llamar directamente a `VMFindBestAction.Execute`)

Llamar directamente a `VMFindBestAction.Execute()` desde el servidor causaría **desincronización inmediata cliente–servidor**, porque:
1. Modifica `VMContext.RandomSeed` (`NextRandom(10000)` en L272).
2. Encola acciones mediante `EnqueueAction()` sin pasar por el flujo de red.
3. Además, `VMFindBestAction.cs` contiene un bug upstream (`validActions.Add(first)` en lugar de `item` al recorrer `pie`).

Por eso se implementará `NpcAutonomyBrain` en el servidor, evaluando en **2 niveles** y emitiendo siempre la acción elegida con `Lot.ForwardCommand(...)`:

- **Nivel 1 — Necesidades y muebles (fórmula de `VMFindBestAction`):**
  1. Recorre candidatos de `Lot.Context.ObjectQueries.WithAutonomy` (saltando `OUT_OF_WORLD`, deshabilitados, plugins EOD excluidos y objetos en cooldown).
  2. Calcula `baseHappy` usando `VMFindBestAction.WeightMotives` y `WorldGlobalProvider.InteractionScore`.
  3. Evalúa `npc.Thread.CheckAction(action, auto: true)` (respeta permisos `Visitor`, objetos rotos y reglas del propio objeto).
  4. Puntúa el delta de motivos con personalidad/habilidades y atenúa por distancia con `TTAB.VisitorAttenuationValues`.
  5. Filtra `UseCount == 0` o interacciones `Joinable`, toma el top-4 y elige por aleatoriedad ponderada usando un **`System.Random` privado** (nunca `Lot.Context.RandomSeed`).
  6. Despacha `VMNetInteractionCmd` vía `Lot.ForwardCommand(...)`.
- **Nivel 2 — Social y respaldo para objetos TSO sin anuncios:**
  - En TSO muchos objetos/interacciones sociales tienen pocos o ningún anuncio en `AutoInteractions`.
  - Si las necesidades están bien o Nivel 1 no devuelve acción válida:
    - Con probabilidad moderada (y respetando cooldown social), consulta `GetPieMenu(vm, npc, includeHidden: false, includeGlobal: false)` sobre el jugador humano u otros NPCs cercanos y elige una charla/saludo seguro.
    - Como alternativa, elige un tile transitable cercano y despacha `VMNetGotoCmd` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetGotoCmd.cs`) para que el vecino pasee naturalmente por el solar.

### 3. Protección obligatoria contra desincronización (Snapshot / Restore)

`VMThread.CheckAction()` → `VMThread.EvaluateCheck()` (`TSOClient/tso.simantics/Engine/VMThread.cs:92–121`) puede alterar registros y estado RNG al ejecutar árboles de comprobación.

Antes de cada evaluación de autonomía en el servidor, `NpcAutonomyBrain` debe guardar en un bloque `try / finally` y restaurar siempre al terminar:
- `Lot.Context.RandomSeed`
- `npc.Thread.TempRegisters`
- `npc.Thread.TempXL`
- `npc.ObjectData[(int)VMStackObjectVariable.HideInteraction]`

### 4. Permisos, convivencia, anti-acaparamiento y anti-atascos

- **Permisos nativos TSO:** al asignar `Permissions = VMTSOAvatarPermissions.Visitor`, `VMThread.CheckAction()` (`VMThread.cs:985–1040`) aplica automáticamente las restricciones del juego (bloquea interacciones sin `AllowVisitors`, objetos rotos salvo reparación y opciones `Debug`).
- **No robar la cama/ducha ni interferir con el jugador:**
  - Descartar o penalizar objetos que ya figuren en `human.Thread.Queue`.
  - Enfriamiento por pareja `(npcId, objectId)` tras cada uso para evitar bucles repetitivos (p. ej. encender/apagar TV sin parar).
  - En solares residenciales, excluir camas y duchas para visitantes: si `Energy < -50` (o al cumplirse el tiempo de visita), el NPC se despide y se va limpiamente con `VMNetSimLeaveCmd`.
- **Interacciones sociales entrantes y diálogos:**
  - Cuando el jugador inicia una interacción social con un NPC, `VMGenericTSOCall` (`TSOClient/tso.simantics/Primitives/VMGenericTSOCall.cs:68–78`, modo `GetInteractionResult = 17`) deja `ActiveAction.InteractionResult = 0` esperando respuesta. `LotNpcManager` lo detecta y tras ~1–2 s envía `VMNetInteractionResultCmd` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetInteractionResultCmd.cs`, `Accepted = true` si la relación es `>= -20`).
  - Si `npc.Thread.BlockingState is VMDialogResult`, responder automáticamente con `VMNetDialogResponseCmd { ResponseCode = 0, ResponseText = "" }` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetDialogResponseCmd.cs`) para evitar que el NPC quede bloqueado 60 s.
- **Filtro EOD y watchdog de atascos:**
  - Excluir objetos con plugins EOD interactivos registrados en `VMEODServer.IDToHandler` (`TSOClient/tso.simantics/NetPlay/EODs/VMEODServer.cs:27`) — casinos, pizzería, banda, laberinto, percheros, cajas registradoras, etc.
  - Si por algún motivo `npc.Thread.EODConnection != null`, desconectar con `Lot.EODHost.ForceDisconnect(npc)` y cancelar la acción con `VMNetInteractionCancelCmd` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetInteractionCancelCmd.cs`).
  - Watchdog de duración máxima por acción (p. ej. 90–120 s simulados sin completar): cancela con `VMNetInteractionCancelCmd` y aplica cooldown al objeto para ese NPC.

---

## D) Reglas de aparición y convivencia (configurable en `SoloOfflineConfig`)

### 1. Nuevos ajustes en `TSOClient/tso.common/SoloOfflineConfig.cs`

Todas las opciones se ignoran si `!ArchiveConfiguration.IsSoloOffline` y deben copiarse en `SoloOfflineConfig.Clone()`:

| Propiedad JSON | Tipo | Default | Propósito |
|---|---|---|---|
| `enableNpcNeighbors` (`EnableNpcNeighbors`) | `bool` | `true` | Interruptor maestro para activar/desactivar vecinos NPC. |
| `npcCatalogSize` (`NpcCatalogSize`) | `int` | `8` | Número objetivo de vecinos en el catálogo inicial de SQLite. |
| `maxNpcsOnResidentialLot` (`MaxNpcsOnResidentialLot`) | `int` | `2` | Máximo simultáneo en solares residenciales del jugador. |
| `maxNpcsOnCommunityLot` (`MaxNpcsOnCommunityLot`) | `int` | `5` | Máximo simultáneo en solares comunitarios o temáticos. |
| `npcVisitDurationMinutes` (`NpcVisitDurationMinutes`) | `int` | `20` | Duración media de cada visita en minutos simulados antes de despedirse. |
| `npcAllowSocialInit` (`NpcAllowSocialInit`) | `bool` | `true` | Permite a los NPCs iniciar saludos/charlas con el jugador (con cooldown). |

### 2. Reglas según tipo de solar (`LotCategory` en `TSOClient/tso.common/Enum/LotCategory.cs`)

- **0 NPCs (desactivado):**
  - `JobLot` (los solares de trabajo ya gestionan sus propios NPCs; los compañeros de trabajo son objeto de fases posteriores).
  - `TransientLot` / `Context.Action.IsCleanup()` / `UnownedLot`.
  - `IsSpectatorMode == true`.
  - Solares cerrados por privacidad (`LotPersist.admit_mode` en modo solo admitidos / bloqueado).
- **Solar residencial del jugador (`LotCategory.residence` o `LotCategory.none`):**
  - Hasta `MaxNpcsOnResidentialLot` (por defecto `2`).
  - Llegadas escalonadas (primer vecino tras ~20–30 s de juego; segundo más tarde).
  - Respeto horario: sin nuevas llegadas de madrugada (00:00–07:00 del reloj TSO).
- **Solares comunitarios y temáticos (`community`, `services`, `skills`, `entertainment`, `shopping`, `welcome`, `games`, `money`, `romance`, `offbeat`):**
  - Hasta `MaxNpcsOnCommunityLot` (por defecto `5`), con rotación periódica de visitantes.
- **Futuro solar propiedad de un vecino:** si `LotPersist.owner_id` coincide con un avatar de la cuenta de sistema, priorizar su entrada primero.

### 3. Pausa, guardado y cierre seguro del solar

- **En pausa / Auto-Pausa en Comprar-Construir (`Lot.SpeedMultiplier <= 0`):** `LotNpcManager` congela sus temporizadores y no genera entradas, salidas ni decisiones.
- **Guardado periódico (`SaveRing()`, cada 10 min reales en `LotContainer.cs:562`):** seguro porque al recargar cualquier `.fsov`, `AttemptLoadRing()` (`LotContainer.cs:489`) ya ejecuta `CleanLot()`, eliminando avatares residuales antes de `Lot.Reset()`.
- **Guardado de avatares (`SaveAvatars()`, cada 1 min real y en `KillTimeout == 1`):** persiste automáticamente relaciones (`fso_relationships`), habilidades y ropa de los NPCs.
- **Cierre del solar (`LotContainer.Shutdown()`, `LotContainer.cs:2523`):** **antes** de `ReturnInvalidObjects()` y `SaveRing()` (L2549), ejecutar `NpcManager.DespawnAllForShutdown()`:
  1. Guardar el estado final de todos los NPCs activos (`SaveAvatars`).
  2. Retirarlos del `VM` (`Delete(true, Lot.Context)` o `CleanLot()`).
  3. Dejar el archivo `.fsov` completamente limpio y sin muebles bloqueados en estado `Occupied`.

---

## E) Riesgos reales y plan en 3 micro-hitos

### 1. Riesgos principales y mitigaciones

| Riesgo | Causa verificada en código | Mitigación concreta |
|---|---|---|
| Fallo en pagos / trigger SQLite `budget < 0` | `fso_avatars_BEFORE_UPDATE` aborta si `budget < 0` en `LotServerGlobalLink.PerformTransaction`. | Presupuesto inicial `25 000–50 000` y recarga automática en `TrySpawnNpc` si baja de `5 000`. |
| Desactivación de velocidades 1x/2x/3x | `UpdateSoloOfflineState()` exige `ClientCount <= 1`. | `LotNpcManager` jamás incrementa `ClientCount` ni registra en `VMServerDriver.Clients`. |
| Desincronización cliente–servidor | `CheckAction`/`EvaluateCheck` y `VMFindBestAction` mutan `RandomSeed`, `TempRegisters`, `TempXL`, `HideInteraction`. | Snapshot/restore en `try / finally`, `System.Random` privado y despacho exclusivo vía `Lot.ForwardCommand(...)`. |
| Rendimiento a velocidad 3x (`10x` = 300 ticks/s) | Evaluar muchos objetos por tick dispararía uso de CPU. | Evaluar **máximo 1 NPC por ciclo**, solo si `Queue.Count == 0`, con doble cooldown (`>= 60` ticks simulados y `>= 300 ms` reales) y tope de candidatos escaneados. |
| Bloqueo por diálogos, EODs o atascos | `VMDialogResult` espera 60 s; EODs abren UI inexistente; rutas fallidas bloquean cola. | Filtro `VMEODServer.IDToHandler`, auto-respuesta `VMNetDialogResponseCmd`, `ForceDisconnect` + `VMNetInteractionCancelCmd` y watchdog de duración. |
| Acaparamiento de cama/ducha o cola del jugador | Visitantes pueden puntuar alto cama/ducha con motivos bajos. | Excluir camas/duchas en solares residenciales, penalizar objetos en `human.Thread.Queue` y despedir al NPC con `VMNetSimLeaveCmd` si `Energy < -50`. |
| Ruptura de `Spectator Mode` o `Free Roam` | `VMNetSimJoinCmd` quita `Spectator`; `TickFreeRoam` procesa todo `VMAvatar`. | Bloquear spawns si `IsSpectatorMode`, resetear en `OnLotReloaded()` y filtrar NPCs en `TickFreeRoam()`. |
| Corrupción o avatares huérfanos en `.fsov` | Guardado al cerrar el solar con NPCs presentes. | `DespawnAllForShutdown()` antes de `SaveRing()` en `Shutdown()` + limpieza existente en `AttemptLoadRing()`. |
| Colisión de nombres en BD existente | Índice `UNIQUE (shard_id, name)` en `fso_avatars`. | Comprobar `SearchExact(shardId, name, 1)` antes de insertar en `SoloNpcSeeder`. |
| Errores en `SqlUsers.Create` / `SqlAvatars.Create` | Sintaxis MySQL `INSERT ... SET` y omisión de `skill_*` / `motive_data`. | Usar `da.ArchiveUsers.Create` + `da.Avatars.UpdateAvatarLotSave` inmediatamente tras crear cada NPC. |

### 2. Plan incremental en 3 micro-hitos

#### Fase 2B — Prototipo mínimo verificable ("Vecinos vivos básicos")
1. Añadir `EnableNpcNeighbors` y los campos básicos a `SoloOfflineConfig.cs` (con `Clone()`).
2. Crear `SoloNpcSeeder` (cuenta `__solo_npc_neighbors` + 6–8 vecinos con aspectos reales de `AvatarCollections`, presupuesto, `fso_outfits`, motivos y habilidades iniciales) invocado desde `ToolRunServer.CommonInit()`.
3. Crear `LotNpcManager` + `NpcAutonomyBrain` v1 dentro de `LotContainer`:
   - Entrada/salida de 1–2 vecinos sin tocar `ClientCount` ni `VMServerDriver.Clients`.
   - Autonomía Nivel 1 (fórmula de `VMFindBestAction` + paseo `VMNetGotoCmd`) con snapshot/restore de RNG/registros y throttling para 3x.
   - Auto-respuesta a sociales entrantes (`VMNetInteractionResultCmd`) y diálogos (`VMNetDialogResponseCmd`).
   - Exclusión en `TickFreeRoam` y `IsSpectatorMode`, y limpieza en `Shutdown()`.
4. **Prueba rápida de aceptación (Fase 2B):**
   - Compilar sin errores y arrancar Quick Start.
   - Confirmar que en la pantalla de selección de avatar **no** aparecen NPCs.
   - Entrar al solar y verificar que llegan 1–2 vecinos al buzón y usan objetos o pasean.
   - Confirmar que las velocidades **Pausa / 1x / 2x / 3x** y la auto-pausa siguen activas y fluidas.
   - Hablar con un vecino, abrir su Person Page y comprobar que la amistad se mantiene tras cerrar y volver a entrar.

#### Fase 2C — Convivencia inteligente y reglas por tipo de solar
- Reglas completas por `LotCategory` (residencial 1–2 vs. comunitario 4–5), horario día/noche y respeto a `admit_mode`.
- Autonomía Nivel 2 (iniciativa social moderada del NPC con cooldown).
- Anti-acaparamiento completo (camas/duchas/cola del jugador) y watchdog anti-EOD/atascos.

#### Fase 2D — Controles UI y pulido
- Interruptor y ajustes visibles en la interfaz Archive/Offline (`UIArchiveCreateServer` o ajustes).
- Opciones para invitar o despedir/expulsar vecinos cómodamente.
- Afinado de frecuencias, duración de visita y rendimiento tras pruebas reales.
