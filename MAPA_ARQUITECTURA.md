# Mapa de Arquitectura — TSO-Offline (`FreeSO` vs `Simitone`)

> **Fase 1 — Auditoría técnica (solo lectura sobre el código base)**
> - **Proyecto editable:** `C:\Proyectos\TSO-Offline\FreeSO` (rama de trabajo `dev-offline`, `master` intacto en `2cf94cc76`)
> - **Referencia de solo lectura:** `C:\Proyectos\TSO-Offline\Simitone`
> - **Datos del juego (intocables):** `C:\Proyectos\TSO-Offline\Archivos-Juego`
> - **Objetivo:** Adaptar el **Modo Archive** de FreeSO a una experiencia offline completa para 1 jugador, manteniendo un interruptor global reversible para poder usar multijugador privado en tiempo real en el futuro.

---

## Resumen Ejecutivo de Arquitectura

Un hallazgo fundamental de esta auditoría es cómo funciona realmente el **Modo Archive** de FreeSO:
1. Incluso en modo offline, `FreeSO` **no** ejecuta un modo de un solo proceso como `Simitone` o `SandboxGameScreen`; sigue levantando una arquitectura **cliente–servidor local completa** en `127.0.0.1` mediante `EmbeddedServer` (`CityServer` + `LotServer` + `TaskServer` + SQLite `fsoarchive.db`).
2. `Simitone` y `FreeSO` **comparten el mismo motor `FSO.SimAntics` (`tso.simantics`)**. Por eso, gran parte de la lógica de velocidades/pausa, interpolación, pausa de audio y autonomía (`VMFindBestAction`) **ya existe** dentro de `FreeSO`, aunque no esté conectada al flujo cliente–servidor del Modo Archive ni a la interfaz TSO.
3. `FreeSO` **ya incluye** un flag `ArchiveConfigFlags.Offline` y un sistema de escalado singleplayer (`EventConfig` + `EventGenerator`) que usa `DynamicTuning` para eliminar penalizaciones de juego en solitario y requisitos de amigos en trabajos sin modificar archivos binarios `.iff`/BHAV.

---

## Bloque A — Configuración e interruptor `OfflineMode`

### 1. Puntos de entrada y arranque del Modo Archive

| Etapa | Archivo y método / clase | Responsabilidad |
|---|---|---|
| Entrada Windows | `TSOClient/FSO.Windows/Program.cs` (`Program.Main`, L21–32) | Inicializa Windows, llama a `FSOProgram.InitWithArguments(args)` y arranca `GameStartProxy.Start(UseDX)` → `TSOGame.Run()` (`TSOClient/tso.client/GameStartProxy.cs:14–22`). |
| Argumentos CLI | `TSOClient/tso.client/FSOProgram.cs` (`InitWithArguments`, L22–158) | Procesa flags (`-dx`, `-gl`, `-ts1`, `-tso`, `-3d`, `-2d`, `-nosound`, etc.), carga `GlobalSettings.Default` y configura `FSOEnvironment` (`TSOClient/tso.common/FSOEnvironment.cs`). |
| Arranque cliente | `TSOClient/tso.client/GameController.cs` (`Start` L71–84, `ShowLogin` L145–149, `InitializeArchive` L303–310) | Carga `VMContext.InitVMConfig(false)` y `Content.Init(...)` (`LoadingScreenController.cs:13–22`), y abre `ConnectArchiveController` en modo `Landing` (`UIArchiveLandingDialog`). |
| Inicio rápido (`Quick Start`) | `TSOClient/tso.client/UI/Archive/UIArchiveLandingDialog.cs` (L113–138) + `TSOClient/tso.client/Utils/ArchiveServerFactory.cs` (`GetQuickStartConfig`, L28–40) | Toma `ClientArchiveConfiguration.Default.ToHostConfig()`, activa `ArchiveConfigFlags.QuickStartDesirable` (`Offline \| AllowLotCreation \| AllowSimCreation \| AllOpenable`), limpia `QuickStartUndesirable` (`UPnP \| ReducedTickRate \| Verification`) y fija puertos `33101`/`34101`. |
| Crear/Hostear servidor | `TSOClient/tso.client/UI/Archive/UIArchiveCreateServer.cs` (L57–70, L95, L570–583) | Permite elegir guardado (`ArchiveManifest`), marcar flags (incluido `Offline` en L59), editar puertos, eventos (`UIArchiveEventsDialog`) y escala de juego (`UIArchiveGameplayScale`); persiste `archiveConfig.json` y `events.json`. |
| Preparación y arranque | `TSOClient/tso.client/Utils/ArchiveServerFactory.cs` (`Prepare` L438–457, `StartWithConfig` L489–525) | Valida `{dataDir}/fsoarchive.db`, carga `events.json` (`Config.LoadEvents()`), solo intenta UPnP si `UPnP && !Offline`, y llama a `ConnectArchiveController.CreateServer(Config)`. |
| Creación de `EmbeddedServer` | `TSOClient/tso.client/Controllers/ConnectArchiveController.cs` (`CreateServer`, L223–239) | Instancia `new EmbeddedServer(config)`, llama a `embedded.Start()`, lo registra en `GameController.Server` (L41, L581) y conecta al cliente a `127.0.0.1:{config.CityPort}`. |
| Hilo del servidor embebido | `TSOClient/FSO.Server/Embedded/EmbeddedServer.cs` (`Start`, L29–64) | Crea `ServerThread`, llama a `ArchiveConfigBuilder.Build(Config)` (L34), construye un `StandardKernel` de Ninject con `new ServerConfigurationModule(config)` (sin leer `config.json`) y ejecuta `ToolRunServer.RunEmbedded(...)`. |
| Construcción de config embebida | `TSOClient/FSO.Server/Embedded/ArchiveConfigBuilder.cs` (`Build`, L7–177) | L15 fija `binding = Offline ? "127.0.0.1" : "0.0.0.0"`. Configura SQLite (`fsoarchive.db`), `Archive = config`, `Events = config.Events`, `SimNFS`, `Services.Tasks` (puerto `35101`, tareas `prune_database`, `bonus`, `job_balance`, `neighborhood_tick`, `birthday_gift`), `Services.Cities` (`ID = 1`, `Initial_Funds`), y `Services.Lots` (`Max_Lots = 100`, `Tick_Rate_Divider = ReducedTickRate ? 4 : 1`, `Hollow_Sync_Frequency = 5000`). |
| Inicialización común | `TSOClient/FSO.Server/ToolRunServer.cs` (`RunEmbedded` L54–129, `CommonInit` L131–244, `Run` L291–297) | Si `Config.Events.HasValue`, ejecuta `EventGenerator.GenerateEvents(...)` (L152). Copia `Config.Archive` a `CityServerConfiguration.Archive` (L180) y `LotServerConfiguration.Archive` (L201). Crea kernels hijos para `CityServer`, `LotServer` y `TaskServer`. En servidor dedicado (`ToolRunServer.Run()`, L291–297), **elimina automáticamente** `ArchiveConfigFlags.Offline` y activa `DedicatedServer`. |
| Servidor independiente (CLI) | `TSOClient/FSO.Server/Program.cs` (L21–123) + `ProgramOptions.cs` | Arranca `ToolRunServer` leyendo `config.json` desde disco mediante `ServerConfigurationModule()`. |

### 2. Archivos y clases de configuración existentes

| Clase | Archivo | Formato / Ruta en disco | Alcance |
|---|---|---|---|
| `GlobalSettings` | `TSOClient/FSO.UI/GlobalSettings.cs` | `IniConfig` → `{UserDir}/config.ini` | Solo cliente (gráficos, audio, ruta TSO, `ArchiveClientGUID`, `TS1HybridEnable`, `TS1FreeWill`). |
| `ClientArchiveConfiguration` | `TSOClient/tso.common/ArchiveConfiguration.cs:140–342` | `JsonConfig` → `{UserDir}/archiveConfig.json` | Cliente Archive + valores por defecto de auto-hosting (`PlayerName`, `Flags`, `CityPort`, `LotPort`, `JoinHistory`). |
| `ArchiveConfiguration` | `TSOClient/tso.common/ArchiveConfiguration.cs:34–91` | DTO JSON (en memoria / dentro de `config.json`) | Compartida cliente/servidor (`Name`, `Flags`, `ArchiveDataDirectory`, `CityPort`, `LotPort`, `InitialFunds`, `Events`, `GameScale`). |
| `ArchiveManifest` | `TSOClient/tso.client/Model/Archive/ArchiveManifest.cs` | `IniConfig` → `Content/ArchiveCities/<City>/archive.ini` | Metadatos de cada ciudad/guardado (`Name`, `Map`, `LocalDir`, `Template`). |
| `EventConfig` | `TSOClient/tso.common/EventConfig.cs:44–109` | JSON → `{ArchiveDataDirectory}/events.json` | Eventos estacionales y **escala singleplayer** (`skillSpeed`, `payoutScale`, `singleplayerPenalty`, `speedyJobProgression`, `maxObjectLimit`). |
| `ServerConfiguration` | `TSOClient/FSO.Server/ServerConfiguration.cs:15–54` | JSON (`config.json` o `ArchiveConfigBuilder.Build()`) | Configuración completa del servidor (`Database`, `Services`, `Archive`, `Events`). |

### 3. Hallazgo clave: `ArchiveConfigFlags.Offline` y propagación actual

- `ArchiveConfigFlags.Offline` (`1 << 0`) **ya existe** en `TSOClient/tso.common/ArchiveConfiguration.cs:10` (etiqueta UI `"Offline Mode"` en `_f128_archivestrings.cst:200`).
- **Propagación ya cableada en red:**
  - `CityServer.ArchiveHandshake()` (`TSOClient/FSO.Server/Servers/City/CityServer.cs:45–66`) envía `RequestClientSessionArchive` (`TSOClient/FSO.Server.Protocol/Aries/Packets/RequestClientSessionArchive.cs:15`), que serializa `ArchiveConfig = Config.Archive.Flags` como `uint32`.
  - El cliente lo guarda en `CityConnectionRegulator.ArchiveConfig` (`TSOClient/tso.client/Regulators/CityConnectionRegulator.cs:426`), accesible en `Network.ArchiveConfig` (`Network.cs:20`) y `CoreGameScreenController.ArchiveConfig` (`CoreGameScreenController.cs:49`).
  - `LotContainer` (`TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs`) recibe `Config.Archive` (`LotServerConfiguration.cs:45`) y vuelca flags a `Lot.TSOState.Flags` (`VMTSOLotStateFlags` en `TSOClient/tso.simantics/Model/TSOPlatform/VMTSOLotState.cs:11–18`) dentro de `RefreshLotState()` (L915–930).
- **Qué hace hoy `ArchiveConfigFlags.Offline` (y qué NO hace):**
  - Sí hace: fija binding en `127.0.0.1` (`ArchiveConfigBuilder.cs:15`), omite UPnP (`ArchiveServerFactory.cs:491`), oculta hints/UI de hosting multijugador (`UIArchiveHostInformation.cs:214`, `CoreGameScreen.cs:401`) y se limpia en `ToolRunServer.Run()` (L295).
  - **No** afecta todavía a velocidad de simulación, bucle de `LotContainer`, controles de velocidad del HUD, bots NPC ni `JobBalanceTask`.
- **Nota:** `ArchiveConfiguration.GameScale` (`ArchiveConfiguration.cs:51, 195`) es una propiedad `float = 1` sin uso actual.

### 4. Lugar más limpio para añadir el interruptor `OfflineMode` / `SoloOfflineConfig`

`TSOClient/tso.common` (`FSO.Common`) es referenciado por **todas las capas** (`tso.client`, `FSO.Server`, `FSO.Server.Protocol` y `tso.simantics`), lo que lo convierte en la única fuente de verdad más limpia.

**Diseño recomendado en 2 capas (100% reversible para multijugador privado):**

1. **Bandera maestra sincronizada por protocolo en `ArchiveConfigFlags`** (`TSOClient/tso.common/ArchiveConfiguration.cs:7–32`):
   - Añadir un bit nuevo y libre en la máscara `uint` (p. ej. `SoloOffline = 1 << 17`; los bits `15` y `17..31` están libres), activado por defecto en `QuickStartDesirable` y acoplado a `Offline` (`!Offline` o `DedicatedServer` lo fuerzan a desactivado).
   - **Ventaja:** **cero cambios de protocolo binario**; `RequestClientSessionArchive` ya envía `ArchiveConfigFlags` como `uint32` en cada conexión.
2. **Subopciones detalladas en `SoloOfflineConfig`** (nuevo archivo futuro `TSOClient/tso.common/SoloOfflineConfig.cs`):
   - Adjuntar `[JsonProperty("soloOffline")] public SoloOfflineConfig SoloOffline { get; set; }` a `ArchiveConfiguration` y `ClientArchiveConfiguration` (persistido en `archiveConfig.json`, copiado en `ToHostConfig()`/`ApplyHostConfig()`).
   - Propiedad calculada en `ArchiveConfiguration`:
     ```csharp
     [JsonIgnore]
     public bool IsSoloOffline => Flags.HasFlag(ArchiveConfigFlags.Offline) && Flags.HasFlag(ArchiveConfigFlags.SoloOffline);
     ```
   - Subinterruptores previstos (todos ignorados si `!IsSoloOffline`): `EnableSpeedControls`, `EnableSoloJobBalance`, `EnableNpcCoworkers`, `EnableNpcVisitors`, `DisableMultiplayerTimeouts`.

**Cableado en cada subsistema:**
- **Cliente UI (`CoreGameScreen`, `UIUCP`):** leer `CoreGameScreenController.ArchiveConfig` (proviene del servidor, así al conectarse en el futuro a un servidor multijugador privado los controles solo se ocultan automáticamente).
- **`EmbeddedServer` / `ArchiveConfigBuilder`:** ya transporta `ServerConfiguration.Archive = config`; puede forzar `Tick_Rate_Divider = 1` cuando `config.IsSoloOffline`.
- **`CityServer` / `JobMatchmaker`:** ya tienen `CityServerConfiguration.Archive` (`ToolRunServer.CommonInit:180`); inyectar `CityServerContext` o `CityServerConfiguration`.
- **`LotServer` / `LotContainer` / `VM`:** propagar un nuevo bit `VMTSOLotStateFlags.SoloOffline` (`TSOClient/tso.simantics/Model/TSOPlatform/VMTSOLotState.cs:11`) en `LotContainer.RefreshLotState()` (L926) para que `tso.simantics` conozca el modo sin depender de `FSO.Server`.
- **`TaskServer` (`JobBalanceTask`, etc.):** `ServerConfiguration` ya está enlazado como singleton en el kernel raíz de Ninject (`ServerConfiguration.cs:163`), así que basta inyectarlo en `JobBalanceTask` (`TSOClient/FSO.Server/Servers/Tasks/Domain/JobBalanceTask.cs:57`).
- **Opcional CLI:** añadir `-solo` / `-offline` en `FSOProgram.InitWithArguments` (`FSOProgram.cs:71`) para arranque directo a Quick Start offline.

---

## Bloque B — Velocidades del juego (Pausa / 1x / 2x / 3x)

### 1. Cómo lo implementa `Simitone` (referencia de solo lectura)

`Simitone` no tiene servidor ni `LotContainer`: `TS1GameScreen` crea un `VM` directo con `new VMServerDriver(new VMTS1GlobalLinkStub())` (`TS1GameScreen.cs:419–422`) y llama a `vm.Update()` desde el bucle de render (`TS1GameScreen.cs:367`).

- **Mapeo de velocidades en `VM.SpeedMultiplier`:**
  - Pausa → `0` | 1x (Normal) → `1` | 2x (Media) → `3` (90 ticks/s) | 3x (Ultra) → `10` (300 ticks/s).
  - Centinelas negativos: `-1` (modos Comprar/Construir/Opciones: pausa simulación y sonidos, bloquea botones en `UIMainPanel.cs:378–384`); `-2` (diálogo bloqueante TS1: pausa simulación sin pausar audio en `VMDialogPrivateStrings.cs:50–51`).
- **UI y atajos en `Simitone`:**
  - Escritorio: `Simitone/Client/Simitone/Simitone.Client/UI/Panels/Desktop/UIDesktopUCP.cs` (`RemapSpeed`/`ReverseRemap` L70–78, `SpeedButtons` L111–124, `Update` L289–302, `SwitchSpeed` L444–502).
  - Táctil/móvil: `Simitone/Client/Simitone/Simitone.Client/UI/Panels/UIClockPanel.cs` (`Speed1/2/3/P` L27–30, `SwitchSpeed` L153–214).
  - Atajos de teclado: `Simitone/Client/Simitone/Simitone.Client/UI/Screens/TS1GameScreen.cs` (`ChangeSpeedTo` L261–319, teclas `D1`, `D2`, `D3`, `P`, `D0` avance de 1 frame en L327–337).
  - Texturas: `Content/uigraphics/desktop/d_live_speed1..4.png` y `Content/uigraphics/live/speedbtn_1..4.png`.

### 2. Lo que `FreeSO` YA tiene implementado en `FSO.SimAntics` y `tso.world`

| Componente | Archivo y líneas | Estado |
|---|---|---|
| `VM.SpeedMultiplier`, `LastSpeedMultiplier`, `ResetTickAlign()` | `TSOClient/tso.simantics/VM.cs:258–266` | **Presente y funcional** |
| `VM.Update()`: bucle multitick, `World.State.SimSpeed`, pausa/reanudación de audio | `TSOClient/tso.simantics/VM.cs:268–323` | **Presente y funcional** |
| `VM.PreDraw()`: congela `Fraction = 0` en pausa + `VMAvatar.FractionalAnim()` | `TSOClient/tso.simantics/VM.cs:324–335`, `Entities/VMAvatar.cs:763–786` | **Presente y funcional** |
| `VM.InternalTick()`: compuerta del reloj + limitación de luces al acelerar | `TSOClient/tso.simantics/VM.cs:403–449` | **Presente y funcional** |
| `WorldState.SimSpeed` / `FramePerDraw` / `ParticleComponent` | `TSOClient/tso.world/WorldState.cs:106,181`, `ParticleComponent.cs:111` | **Presente y funcional** |
| `VMAmbientSound.Pause()/Resume()` y `HITSound.Pause()/Resume()` | `TSOClient/tso.simantics/Engine/VMAmbientSound.cs:444–460`, `tso.sound/HITSound.cs:109–111` | **Presente y funcional** |
| `SandboxGameScreen.ChangeSpeedTo()` + teclas `1/2/3/P/0` | `TSOClient/tso.client/UI/Screens/SandboxGameScreen.cs:232–316` | **Presente** (solo en Sandbox sin servidor) |
| `UISounds.Speed*` (12 constantes `ui_speed_*`) | `TSOClient/FSO.UI/Model/UISounds.cs:48–59` | **Presente** (verificar si existen en las tablas HIT de TSO) |
| Comando `/speed <0..999>` | `TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetChatCmd.cs:148–159` | **No efectivo en `LotContainer`** (el servidor lo ignora) |
| Comando de red `VMNetSetSpeedCmd` | `TSOClient/tso.simantics/NetPlay/Model/VMNetCommand.cs` | **Ausente** |
| Bucle de velocidad en `LotContainer.Run()` | `TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs` | **Ausente** |
| Botones de velocidad en `UIUCP` / `UILiveMode` | `TSOClient/tso.client/UI/Panels/UIUCP.cs`, `UILiveMode.cs` | **Ausente** (`ucp.uis` y `livepanel.uis` no traen botones de velocidad) |

### 3. Cómo sincroniza hoy `FreeSO` los ticks cliente ↔ servidor

1. **Servidor (`LotHost` → `LotContainer` → `VMServerDriver`):**
   - `LotHostEntry` (`FSO.Server/Servers/Lot/Domain/LotHost.cs:483–570`) lanza dos hilos por solar: `MainThread` (`LotContainer.Run()`) y `BackgroundThread` (`_DigestBackground()`).
   - **Watchdog 1 (`LotHostEntry._DigestBackground`, L494–570):** aborta el solar si pasan **30 s** (`BACKGROUND_TIMEOUT_SECONDS = 30`) sin recibir un keep-alive (`Host.InBackground(null)`).
   - **Watchdog 2 (`LotHost.CheckLiveness`, `LotServer.cs:28`, `LotHost.cs:129–141`):** aborta el solar si `Epoch.Now - lot.LastActivity > 90`.
   - **`LotContainer.Run()` (`LotContainer.cs:1239–1457`):** fija `TICKRATE = 30` (L89), ejecuta **1 sola vez** `Lot.Tick()` por iteración (L1280) e **ignora completamente `Lot.SpeedMultiplier`**. Los temporizadores `LOT_SAVE_PERIOD` (18 000 ticks), `AVATAR_SAVE_PERIOD` (1 800 ticks) y `KEEP_ALIVE_PERIOD` (90 ticks) cuentan ticks en lugar de milisegundos reales.
   - **`VMServerDriver.Tick()` (`VMServerDriver.cs:342–427`):** incrementa `InactivityTicks` en `HandleClients()` (aviso a `27000`, expulsión a `36000` ticks, L14–15, L518–524). Si `vm.SpeedMultiplier > 0`, incrementa `TickID`. Agrupa ticks en `VMNetTickList` y los envía como `FSOVMTickBroadcast`.
   - **Reloj:** `VMContext` fija `Clock.TicksPerMinute = 30 * 5 = 150` en TSO (`VMContext.cs:93–96`, frente a `30` en TS1: 1 día TSO = 2 horas reales). `LotContainer.ResyncTime()` (`LotContainer.cs:1158–1170`) fuerza el reloj a `TSOTime.FromUTC(DateTime.UtcNow)`.
2. **Cliente (`LotConnectionRegulator` → `VMClientDriver` → `VM`):**
   - `VMClientDriver.HandleServerMessage()` (`VMClientDriver.cs:222–259`) deserializa `VMNetTickList` en `TickBuffer`. **Bug latente en L245–251:** `TicksPerPacket` solo crece y nunca disminuye (`if (tick.Ticks.Count > TicksPerPacket) TicksPerPacket = tick.Ticks.Count;`).
   - `VMClientDriver.Tick()` (`VMClientDriver.cs:75–184`) acelera a `tickSpeed = 2000` si `TickBuffer.Count > BufferSize * 3`, a `2` si `> BufferSize * 2`, y envía `VMNetPingCmd` si `TickBuffer.Count == 0` y `TicksSinceLastCommand > 45`.

### 4. Archivos exactos a modificar para habilitar Pausa / 1x / 2x / 3x (solo en `OfflineMode` + 1 jugador)

1. **Nuevo comando replicado `VMNetSetSpeedCmd`:**
   - Crear `TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetSetSpeedCmd.cs` (`SpeedMultiplier`).
   - Registrarlo en `TSOClient/tso.simantics/NetPlay/Model/VMNetCommand.cs` (`CmdMap` L11–66 y `VMCommandType` L107–182, p. ej. `SetSpeed = 52`).
   - En `Verify()`: en servidor, permitir únicamente si `vm.AllowSpeedControl` está activo (`OfflineMode && ClientCount <= 1`). En `Execute()`: asignar `vm.SpeedMultiplier = SpeedMultiplier; vm.ResetTickAlign();` de forma determinista en servidor y cliente.
2. **`TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs`:**
   - Actualizar `Lot.AllowSpeedControl = ArchiveOffline && ClientCount <= 1` en `ResetVM`, `AvatarJoin` y `AvatarLeave`. Si entra un 2º cliente, forzar `Lot.ForwardCommand(new VMNetSetSpeedCmd { SpeedMultiplier = 1 })`.
   - En `Run()` (L1265–1450): mantener el bucle base a **30 Hz**:
     - En pausa (`speed == 0`): ejecutar `Lot.Tick()` **1 vez** cada 33,3 ms para seguir bombeando comandos (interacciones, reanudar, construir) y keep-alives sin avanzar la simulación.
     - En aceleración (`speed >= 1`): ejecutar `speed` ticks por frame de 33,3 ms con techo de CPU (degradación suave si el solar pesa mucho) y envío en un único paquete por lote (`FlushTickBuffer()`).
   - Pasar `KeepAliveTicker`, `LotSaveTicker` y `AvatarSaveTicker` a tiempo real usando `timeKeeper.ElapsedMilliseconds` (3 s, 10 min, 1 min) en lugar de conteo de ticks.
   - En L1445, **no** llamar a `ResyncTime()` cuando `ArchiveOffline` esté activo (evita que el reloj vuelva a la hora UTC real ante tirones a 3x/10x).
3. **`TSOClient/tso.simantics/NetPlay/Drivers/VMServerDriver.cs`:**
   - En `HandleClients` (L518–524): no incrementar `InactivityTicks` cuando `vm.SpeedMultiplier <= 0` o `vm.AllowSpeedControl` (evita expulsar al jugador en solo 2 min reales a 10x).
   - En `Tick` (L380–383): corregir el off-by-one de `TickID` al pausar/reanudar (pre-incremento `if (vm.SpeedMultiplier > 0) tick.TickID = ++TickID;`, o usar la bandera ya existente y serializada `VMNetTickList.ImmediateMode` en `VMNetTickList.cs:15,29`).
4. **`TSOClient/tso.simantics/NetPlay/VMNetDriver.cs` y `Drivers/VMClientDriver.cs`:**
   - En `VMNetDriver.InternalTick` (L88–96): silenciar el spam `"Tick wrong (duplicate/early)!"` en pausa (o evitarlo con `ImmediateMode`).
   - En `VMClientDriver.HandleServerMessage` (L245–251): **corregir `TicksPerPacket` monotónico** para que pueda bajar al volver de 10x a 1x (evita lag permanente de ~333 ms).
   - En `VMClientDriver.Tick` (L96–140): escalar los umbrales de `BufferSize` por `Math.Max(1, vm.SpeedMultiplier)` (evita saltos `tickSpeed = 2000` y tirones a 3x/10x) y no inflar `BufferSize` cuando `SpeedMultiplier == 0`.
5. **`TSOClient/tso.client/UI/Panels/UILotControl.cs` (L409, L427):**
   - Proteger `if (vm.SpeedMultiplier == 0) vm.SpeedMultiplier = 1;` con `if (vm.TS1 && vm.SpeedMultiplier == 0)` para que responder a un diálogo no desincronice localmente la velocidad en TSO.
6. **UI y atajos en cliente:**
   - `TSOClient/tso.client/UI/Screens/CoreGameScreen.cs`: propiedad `CanControlSpeed`, método `ChangeSpeedTo(int speed)` enviando `VMNetSetSpeedCmd` (con fallback a `UISounds.Click` si los HIT de TSO no incluyen `ui_speed_*`), y atajos `Keys.D1`, `Keys.D2`, `Keys.D3`, `Keys.P`, `Keys.D0` (+ teclado numérico).
   - `TSOClient/tso.client/UI/Panels/UIUCP.cs` (recomendado junto a `TimeText`, visible en todas las pestañas del solar y oculto en mapa de ciudad o cuando `!CanControlSpeed`; alternativa: `UILiveMode.cs`).
   - 4 sprites de botón en `TSOClient/FSO.Content.TSO/Content/uigraphics/archive/` (Pausa / 1x / 2x / 3x).

### 5. Riesgos clave y mitigaciones

| Riesgo | Causa verificada | Mitigación |
|---|---|---|
| Cierre del solar en pausa | Watchdogs `LotHostEntry._DigestBackground` (30 s) y `LotHost.CheckLiveness` (90 s) | Mantener bucle 30 Hz + `KeepAliveTicker` por reloj real (`ElapsedMilliseconds`). |
| Expulsión por inactividad a 10x | `InactivityTicks` cuenta ticks (`36000` = 2 min reales a 10x) | Desactivar o medir por tiempo real cuando `vm.AllowSpeedControl`. |
| Lag permanente al volver de 3x→1x | `VMClientDriver.TicksPerPacket` nunca decrece | Actualizar `TicksPerPacket` y `BufferSize` a la baja según velocidad actual. |
| Tirones / pantalla de carga a 10x | `TickBuffer.Count > BufferSize * 3` dispara `tickSpeed = 2000` | Escalar umbrales por `Math.Max(1, vm.SpeedMultiplier)` y agrupar paquetes por frame. |
| Guardados SQLite constantes a 10x | `AVATAR_SAVE_PERIOD` / `LOT_SAVE_PERIOD` cuentan ticks | Pasar a intervalos de reloj real (1 min / 10 min). |
| Salto del reloj a hora UTC real | `LotContainer.ResyncTime()` (`TSOTime.FromUTC`) | Desactivar `ResyncTime()` durante modo offline (y considerar offset de reloj persistente más adelante al salir al mapa). |
| Velocidad poco notoria en TSO | `TicksPerMinute = 150` (vs `30` en TS1) | Usar los multiplicadores de Simitone **`0 / 1 / 3 / 10`** etiquetados como Pausa / 1x / 2x / 3x (a 10x, 1 día TSO ≈ 12 min reales). |

---

## Bloque C — Vecinos NPC / Bots en C#

### 1. Representación de avatares, persistencia y entrada/salida del solar

- **`VMAvatar`** (`TSOClient/tso.simantics/Entities/VMAvatar.cs`): hereda de `VMEntity`.
  - GUID de avatares jugador TSO: `TEMPLATE_PERSON = 0x7FD96B54` (L32).
  - Estado y datos: `VMIAvatarState AvatarState` (`VMTSOAvatarState` en TSO, L34), `PersonData[101]` (L67), `MotiveData[16]` (L68), `MotiveDecay` (`VMAvatarMotiveDecay`, L66), outfits/apariencia (L78–125).
  - Salida: `UserLeaveLot(bool instant = false)` (L663–697) cancela cola, encola `LEAVE_LOT_TREE = 8373` y fija `KillTimeout = 0` (`FORCE_DELETE_TIMEOUT = 1800` ticks = 60 s).
- **`VMTSOAvatarState`** (`TSOClient/tso.simantics/Model/TSOPlatform/VMTSOAvatarState.cs`): `Permissions` (`Visitor=0`, `Roommate=1`, `BuildBuyRoommate=2`, `Owner=3`, `Admin=4`), `Flags` (`CanBeRoommate=1`, `NewPlayer=2`, `Mayor=4`, `Spectator=8`, `Debug=16`), `IgnoredAvatars`, `JobInfo`.
- **`VMNetAvatarPersistState`** (`TSOClient/tso.simantics/NetPlay/Model/VMNetAvatarPersistState.cs`): DTO serializable BD ↔ VM (`Apply()` L204–243, `Save()` L245–270).
- **Identificadores clave:**
  - `PersistID` (`uint`): `avatar_id` en BD (`0` para NPCs internos de IFF como criada/jardinero/mascotas). Indexado en `VMContext.ObjectQueries.AvatarsByPersist`.
  - `ObjectID` (`short`): ID temporal dentro del solar.
  - `ActorUID` (`uint`): `PersistID` del avatar que ejecuta cada comando de red.
- **Tablas BD (`FSO.Server.Database`):** `fso_avatars` (`DbAvatar.cs`), `fso_avatar_claims` (bloqueo de sesión activa), `fso_relationships` (sin FK SQL hacia `fso_avatars`), `fso_joblevels`.
- **Flujo de conexión al `LotServer`:**
  1. `LotServer.HandleVoltronSessionResponse` (`FSO.Server/Servers/Lot/LotServer.cs:111–180`) valida el ticket y reclama `fso_avatar_claims`.
  2. `LotHostEntry.TryJoin()` (`LotHost.cs:610–654`) añade a `_Visitors` y llama a `LotContainer.AvatarJoin()` (`LotContainer.cs:1868–1964`).
  3. `AvatarJoin` incrementa `ClientCount++`, carga `DbAvatar` → `StateFromDB()` (L2069–2174) y llama a `VMServerDriver.ConnectClient()` (`VMServerDriver.cs:122–141`).
  4. `VMServerDriver.ConnectClient` registra en `Clients` y encola **`VMNetSimJoinCmd`** (`tso.simantics/NetPlay/Model/Commands/VMNetSimJoinCmd.cs:23–262`, solo servidor: `AcceptFromClient => false`), que instancia `VMAvatar`, lo sitúa junto al buzón, aplica `AvatarState` y lo registra en `AvatarsByPersist`.
  5. Al salir, `LotContainer.AvatarLeave()` (L2376–2388) llama a `VMDriver.DisconnectClient()` → `VMNetSimLeaveCmd` → `sim.UserLeaveLot()` y decrementa `ClientCount--`.
  6. **Cierre automático:** si `ClientCount == 0` (`LotContainer.cs:1271`), el solar se cierra tras 20 s (L1325–1342).
  7. **Guardado:** `LotContainer.SaveAvatars()` (L1823–1834) persiste **todo** `VMAvatar` con `PersistID != 0`.

### 2. Cómo envía un jugador comandos de interacción a muebles/objetos

1. **Clic y menú circular:** `UILotControl.cs:567–578` llama a `obj.GetPieMenu(...)` (`VMEntity.cs:991–1053`), que ejecuta `caller.Thread.CheckAction(action)` (`VMThread.cs:962–1059`) y abre `UIPieMenu`.
2. **Despacho UI (`UIPieMenu.cs:333–404`, `UIInteractionQueue.cs:156–205`):**
   - Suelo → `VMNetGotoCmd { Interaction, Param0, ActorUID, x, y, level }`.
   - Objeto/Avatar → `VMNetInteractionCmd { Interaction, ActorUID, CalleeID, Param0, Global }`.
   - Aceptar/rechazar social → `VMNetInteractionResultCmd { ActionUID, ActorUID, Accepted }`.
   - Cancelar → `VMNetInteractionCancelCmd { ActionUID, ActorUID }`.
3. **Transporte:** `VM.SendCommand()` (`VM.cs:364–368`) → `VMClientDriver.OutgoingCommands` → `FSOVMCommand` por TCP → `LotHost.RouteMessage()` → `LotContainer.Message()` → `VMDriver.SubmitMessage()`.
4. **Verificación y ejecución en servidor:**
   - `VMServerDriver.HandleMessage()` (`VMServerDriver.cs:579–628`) marca `FromNet = true` y **sobrescribe `ActorUID = client.PersistID`** (L626).
   - `VMServerDriver.Tick()` (L356–378) ejecuta `cmd.Verify(vm, caller)`. En `VMNetInteractionCmd.Verify()` (L34–59), si **`!FromNet`** retorna `true` inmediatamente.
   - `VMNetDriver.InternalTick()` (L78–80) resuelve `caller = vm.GetAvatarByPersist(ActorUID)` y ejecuta `cmd.Execute(vm, caller)` → `callee.PushUserInteraction(...)` (`VMEntity.cs:1100–1109`) → `caller.Thread.EnqueueAction(action)` (`VMThread.cs:766–826`).
   - Se empaqueta en `VMNetTick` y se difunde vía `FSOVMTickBroadcast` a todos los clientes.

### 3. Infraestructura de autonomía existente (`FreeSO` ya contiene el código de `Simitone`)

- **`VMFindBestAction`** (`TSOClient/tso.simantics/Primitives/VMFindBestAction.cs:46–339`) ya está registrado en Opcode 65 (`find_best_action`) **tanto en modo TS1 como en modo TSO** (`VMContext.cs:443–448`).
- `VMObjectQueries.WithAutonomy` (`VMObjectQueries.cs:18, 201–204, 242–245`) ya mantiene el índice de todos los objetos del solar con `TTAB.AutoInteractions.Length > 0`.
- `WorldGlobalProvider.InitCurves()` (`tso.content/WorldGlobalProvider.cs:45–52`) ya carga las curvas `InteractionScore` (`STR 501`) y `HappyWeight` (`STR 502`) desde `global.iff` **también en modo TSO**.
- **Por qué los avatares TSO no actúan solos hoy:** su árbol BHAV `Main` de `TEMPLATE_PERSON` (`0x7FD96B54`) solo espera acciones encoladas por el usuario y nunca invoca `find_best_action`. (Por su parte, `SimitoneNeighbourGenerator.cs` y `VMTS1Activator.cs` son exclusivos de archivos TS1 y no aplican al servidor TSO).

### 4. Punto más limpio para inyectar bots IA en C# (sin tocar BHAV/IFF)

**Inyección recomendada: clase `LotBotManager` dentro de `LotContainer`** (`FSO.Server/Servers/Lot/Domain/LotContainer.cs`), ejecutada en `LotContainer.Run()` justo tras `Lot.Tick()` (L1281–1385).

**Por qué es la arquitectura más limpia:**
- **Cero modificaciones a binarios `.iff`/BHAV** (usan `TEMPLATE_PERSON = 0x7FD96B54`).
- **Cero cambios de red ni de cliente**: todas las acciones se envían con **`Lot.ForwardCommand(...)`** (`VM.cs:376–379`, que deja `FromNet = false` y replica todo determinísticamente vía `FSOVMTickBroadcast`): `VMNetSimJoinCmd`, `VMNetInteractionCmd`, `VMNetGotoCmd`, `VMNetInteractionCancelCmd`, `VMNetInteractionResultCmd`, `VMNetDialogResponseCmd`, `VMNetChatCmd`, `VMNetSimLeaveCmd`.
- **No contamina `ClientCount` ni `VMServerDriver.Clients`:** los bots no crean sesiones TCP falsas, no disparan kicks de inactividad y el solar se sigue cerrando limpiamente 20 s después de que salga el jugador humano.
- La interfaz cliente (`UIVMPersonButton`, `UIPersonGrid`, `UIChatPanel`) los muestra automáticamente como vecinos visitantes normales.

**Motor de decisión (`BotAutonomyEvaluator`):**
- Reutilizar la puntuación de motivos/curvas de `VMFindBestAction` sobre `Lot.Context.ObjectQueries.WithAutonomy` + `TTAB.AutoInteractions` + `CheckAction(..., auto: true)`.
- Añadir **respaldo para objetos TSO con poca publicidad de motivos**: muestrear `VMGameObject`s y otros `VMAvatar`s con `GetPieMenu(..., includeHidden: false, includeGlobal: false)` + paseos aleatorios con `VMNetGotoCmd` y enfriamiento por objeto para evitar bucles.

**Salvaguardas críticas obligatorias:**
1. **Evitar desincronización de RNG/VM:** `CheckAction`/`GetPieMenu` pueden ejecutar BHAVs que alteran `Lot.Context.RandomSeed`, `TempRegisters`, `TempXL` y `HideInteraction`. Guardar y restaurar esos 4 valores alrededor de cada evaluación de solo servidor, y usar un `System.Random` privado dentro de `LotBotManager`.
2. **Interacciones sociales y diálogos:** detectar acciones entrantes con `q.InteractionResult == 0` (`VMGenericTSOCall.cs:68–78`) y responder con `VMNetInteractionResultCmd`; detectar `bot.Thread.BlockingState is VMDialogResult` y responder con `VMNetDialogResponseCmd` para que no se bloqueen 60 s.
3. **Filtro EOD y acciones atascadas:** excluir objetos con plugins EOD (casinos, percheros, pizza/banda/comercio), cancelar con `VMNetInteractionCancelCmd` si `bot.Thread.EODConnection != null` o si una acción dura demasiado, y programar despedidas naturales con `VMNetSimLeaveCmd`.
4. **Limpieza:** despawn de bots en `LotContainer.Shutdown()` (antes de `SaveRing()` L2342) y llamada a `BotManager.OnLotReloaded()` en transiciones de Spectator Mode (`LotContainer.cs:1473–1555`). Omitir `VMTSOAvatarFlags.CanBeRoommate` para evitar solicitudes accidentales de compañero de piso.

**Persistencia de bots — Comparativa:**

| Criterio | Opción A: `PersistID` sintético (p. ej. `0xF0000001+`) | Opción B: Filas reales en `fso_avatars` (cuenta de sistema `npc_neighbors`) — **Recomendada** |
|---|---|---|
| Person Page y `DataService` | Fallan / devuelven `null`. | **Funcionan nativamente** (bio, outfits, habilidades, edad). |
| Amistades persistentes (`fso_relationships`) | Se pierden o dejan filas huérfanas. | **Funcionan nativamente** y cuentan como amigos reales. |
| Pagos/propinas (`PerformTransaction`) | Fallan (`Transaction` devuelve `null`). | **Funcionan nativamente** (presupuesto real). |
| Protección de datos del jugador | Hay que omitir `BotIds` en `SaveAvatars` (L1828). | Filtrar estrictamente por `user_id` de sistema y verificar `AvatarClaims.GetByAvatarID(id) == null`. |

---

## Bloque D — Trabajos cooperativos y balanceo

### 1. Dos sistemas de trabajo completamente separados

- **Sistema A — Solares de trabajo dedicados (instanciados):** Robot Factory (`job_type = 1`), Restaurant Waiter (`2`; Cook `3` deshabilitado), Nightclub DJ (`4`) y Dancer (`5`).
  - Flujo: `VMOnlineJobsCall.cs` (`GotoJobLot` → `0x200`, `GetRandomJob` devuelve `{1, 2, 4, 5}`, `IsJobAvailable` excluye `3`) → `JoinLotHandler.cs` (L48–72) → `LotAllocations.cs` (L140–170) → `JobMatchmaker.cs` (`JobXMLName`, `JobGradeToLotGroup`, `JobPlayerLimit = {4,4,4,4,4}`, sin mínimo) → `LotHost.TryAcceptClaim()` → `LotContainer.BlueprintReset()` (`housedata/blueprints/{JobXMLName}{lotID:00}_00.xml`).
  - `LotContainer.JobTuningFilter` (L182–188) solo admite en solares de trabajo las claves: `"oj-rest-controller.iff"`, `"oj-robotfactorycontroller.iff"`, `"oj-nc-controller.iff"`, `"income_mul"`.
- **Sistema B — Objetos cooperativos en solares de jugador (EOD):** registrados en `TSOClient/tso.simantics/NetPlay/EODs/VMEODServer.cs:26–66` (`IDToHandler`).

### 2. ¿Dónde se controla el mínimo de jugadores? (C# vs binarios `.iff`/BHAV)

| Trabajo / Objeto | Tipo | Mínimo | ¿En C#? | ¿En binario `.iff`/BHAV? |
|---|---|---|---|---|
| **Robot Factory** | Solar de trabajo | **1 (jugable solo)** | No (solo máx. 4 en `JobMatchmaker`) | No (la ronda arranca por horario laboral; máx. 6 en OTF) |
| **Restaurant (Camarero)** | Solar de trabajo | **1 (jugable solo)** | No (solo máx. 4; Cocinero=3 desactivado en `VMOnlineJobsCall`) | No (genera 3 chefs NPC y 1 ayudante NPC vía `oj-rest-controller.otf`) |
| **Nightclub (DJ / Dancer)** | Solar de trabajo | **1 (jugable solo)** | No (el check de 4 plataformas en `VMEODNightclubControllerPlugin.cs:118–126` está comentado) | No (genera 16 bailarines NPC; solo máx. 4 DJs / 4 Dancers) |
| **Pizza Maker** | Objeto EOD (`0xea47ae39`) | **4** | **SÍ** (`VMEODPizzaMakerPlugin.cs`: `Players[4]`, espera `count == 4`, `RingPhone` a `Players[1]`, `Bake` 0..3) | **SÍ (acoplado)** (`pizzamaker.iff` BHAV `4099`/`4125`/`4127`/`4134`) + UI `UIPizzaMakerEOD.cs` |
| **Code Cracker / Paper Chase** | Objeto EOD (`0xca418206`) | **3** | **SÍ** (`VMEODPaperChasePlugin.cs`: `EODLobby(3)`, `Lobby.IsFull()`, `CheckAllLettersSet`) | **SÍ (acoplado)** (`jobpaperchase.iff` espera slots `1..3`) + UI `UIPaperChaseEOD.cs` |
| **Band / Jam Session** | Objeto EOD (`0x8ADFC7A2`) | **4** | **SÍ** (`VMEODBandPlugin.cs`: `EODLobby(4)`, `Lobby.IsFull()`, `ValidateRockOn > 1`) | **SÍ (acoplado)** (`jobobjband.iff` BHAV `4102`/`4101`/`4115`/`4117`/`4119`) + UI `UIBandEOD.cs` |
| **2-Person Maze** | Objeto EOD (`0x4A245A22`) | **2** | **SÍ** (`VMEODTwoPersonJobObjectMazePlugin.cs`: exige `LogicPlayer` y `CharismaPlayer`) | **Mínimo** (`jobobject2person.iff` BHAV `4099` solo recibe `Success`/`Failure`; UI asimétrica mapa vs flechas en `UITwoPersonJobObjectMazeEOD.cs`) |
| **War Game** *(no laboral)* | Objeto EOD (`0x2D642D39`) | **2** | **SÍ** (`VMEODWarGamePlugin.cs:55,134`) | Acoplado a jugadores Azul/Rojo |

- **Bloqueo real en solares de trabajo (Robot Factory, Restaurant, Nightclub):** NO es el mínimo de jugadores, sino los **requisitos de amigos entrantes (`0..15`) y XP (`0..1000`, solo `2 XP/ronda`)** en `oj-robotfactorycontroller.otf`, `oj-rest-controller.otf` y `oj-nc-controller.otf`.
- **Viabilidad de adaptar objetos cooperativos en C# sin tocar `.iff`:**
  - **2-Person Maze:** el más limpio y directo (basta modo solo en plugin + UI combinada mapa/controles).
  - **Pizza Maker, Paper Chase y Band:** viables en C# relajando `Lobby.IsFull()`, redirigiendo llamadas (`Players[1]`) y simulando compañeros virtuales/secuenciales, cuidando las animaciones de estaciones vacías. *(Además, `jobobjband.iff` ya incluye práctica individual en BHAV `4128` sin EOD).*

### 3. Dónde viven las velocidades de habilidades, necesidades, pagos y balanceo

| Área | Archivo / Tabla / Clase | Detalle |
|---|---|---|
| Decaimiento de necesidades | `TSOClient/tuning.dat` + `TSOClient/tso.simantics/Entities/VMAvatarMotiveDecay.cs:56–155` | Lee `"lotmotives"` y `"simmotives"` cada minuto de juego (L144 tiene `frac /= 2` hardcodeado para Social). |
| Ganancia y límite (overfill) de necesidades | `TSOClient/tso.simantics/Model/VMMotiveChange.cs:48–75`, `VMTuningCache.cs:16–21`, `VMAvatar.cs:1007–1014` | Escala según `LotMotives`, `1.5x` en solares de Servicios y techo `"overfill"` vía `DynamicTuning`. |
| Sobrescritura en caliente (`DynamicTuning`) | `tso.common/Model/DynamicTuning.cs`, `FSO.Server.Database/DA/Tuning/DbTuning.cs`, `tso.simantics/Entities/VMEntityTuning.cs:10–36`, `VMMemory.cs:363–421` | Permite sobrescribir **cualquier** tabla BCON/OTF en C#/BD (`fso_tuning`) antes de consultar el `.iff` binario (offsets: local `+4096`, semiglobal `+8192`, global `+256`). |
| Velocidad de habilidades y penalización solo/grupo | `skillobjects.iff` / `FSO.Content.TSO/Content/Patch/Tuning/skillobjects.otf` | Tablas `8192` (base), `8196` (pagos grupo), `8198` (bonus amigos en no-pago: la penalización solitaria), `8200` (segundos por nivel `0..10`), `8204` (coste de necesidades), `8207` (bonos de objetos solo, reescritos por `JobBalanceTask.cs:150–163`). |
| Multiplicador de habilidades en C# | `TSOClient/tso.simantics/Entities/VMAvatar.cs:832–841, 944–966` | `SkillGameplayMul(vm)` según categoría de solar y `SkillMode`. |
| Bloqueo y degradación de habilidades | `LotContainer.cs:2097`, `VMNetSkillLockCmd.cs:26–38`, `jobdegrade.otf` | Límite `SkillLock = 20 + age / 7`; degradación controlada por `jobdegrade.iff` tabla `4096` (0). |
| Multiplicador global de ingresos | `TSOClient/tso.simantics/Primitives/VMTransferFunds.cs:29–60, 88–106` | `income_mul 0 0` (todos los trabajos/objetos) e `income_mul 0 1` (objetos de habilidad/dinero solo). |
| Elecciones de alcalde | `FSO.Server/Servers/City/CityServerConfiguration.cs:31` | `Min_Nominations = 3` (bloquea elecciones en solitario si no se baja a `1`). |

### 4. Balanceo singleplayer YA incluido en `FreeSO` (cero edición de `.iff`)

`FSO.Server/Utils/EventGenerator.cs` (L142–312, invocado en `ToolRunServer.cs:152`) ya lee `tso.common/EventConfig.cs` (`events.json`, editable en `UIArchiveGameplayScale.cs` con defaults en `ArchiveCities/Empty/data/events.json:230–236`):
- `skillSpeed = 5.0` → divide los tiempos de subida (`skillobjects.iff` tabla `8` y `global.iff` tabla `29` índice `1`).
- `payoutScale = 5.0` → fija `income_mul 0 0`.
- `singleplayerPenalty = 0.0` → traslada el bonus de grupo (`skillobjects.iff` tabla `6` y tabla `4` + `income_mul 0 1`) al caso de `0` compañeros.
- `speedyJobProgression = 1` → pone a **`0` todos los requisitos de amigos** y reduce el XP a ~1 jornada por ascenso en Robot Factory, Restaurant y Nightclub (ya permitidos por `LotContainer.JobTuningFilter`).
- `maxObjectLimit = true` → fija `special 0 4 = 2400`.

**Palancas adicionales limpias en C# / `DynamicTuning`:**
- Desactivar/suavizar degradación de habilidades vía `DynamicTuning` (`jobdegrade.iff 0 2 = 0`) o subiendo `state.SkillLock` en `LotContainer.cs:2097` (p. ej. `60`).
- Ajustar ritmo de necesidades y `"overfill"` vía `DynamicTuning` o añadiendo un multiplicador en `VMAvatarMotiveDecay.cs` (especialmente útil para frenar el decaimiento de Social sin otros jugadores).
- Añadir `"oj-rest-patron.iff"` a `LotContainer.JobTuningFilter` (`LotContainer.cs:182`) si se desea ajustar paciencia/precios de clientes NPC del restaurante.

---

## Evaluación de dificultad del Primer Cambio (`OfflineMode` + Pausa / 1x / 2x / 3x)

- **Dificultad real: MEDIA** (~1–2 días de implementación y pruebas cuidadas).
- **Por qué no es alta:** tanto el interruptor base (`ArchiveConfigFlags.Offline` + propagación por handshake) como ~80% de la simulación de velocidades (`VM.Update`, `WorldState.SimSpeed`, `VMAvatar.FractionalAnim`, pausa/reanudación de audio en `VMAmbientSound`/`HITSound`, `UISounds.Speed*`) **ya existen** en `FreeSO` gracias al motor compartido con `Simitone`.
- **Dónde está el trabajo real:**
  1. Adaptar la tubería cliente–servidor local (`LotContainer.Run()`, `VMServerDriver`, `VMClientDriver`, nuevo `VMNetSetSpeedCmd`) para que Pausa y 3x/10x funcionen sin activar watchdogs, kicks de inactividad, reseteos de reloj UTC ni el lag permanente de `TicksPerPacket`.
  2. Crear e integrar los 4 botones (Pausa / 1x / 2x / 3x) en `UIUCP` y los atajos de teclado en `CoreGameScreen`, mostrándolos solo cuando el interruptor offline esté activo y haya 1 solo jugador en el solar.

### Orden recomendado para el siguiente paso (Fase 2)
1. Definir `ArchiveConfigFlags.SoloOffline` + `SoloOfflineConfig` en `tso.common` y propagarlo a `VMTSOLotStateFlags` y `CoreGameScreenController`.
2. Añadir `VMNetSetSpeedCmd` y ajustar `LotContainer.Run()`, `VMServerDriver`, `VMClientDriver` y `UILotControl`.
3. Añadir botones en `UIUCP` + sprites + atajos de teclado en `CoreGameScreen` con fallback de sonido.
4. Probar exhaustivamente: pausa prolongada (>2 min), transiciones `1x → 3x → 1x`, guardado de avatar y solar, audio, diálogos, y desactivar el interruptor para confirmar que el modo multijugador privado sigue intacto.
