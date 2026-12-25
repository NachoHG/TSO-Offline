# Diseño Técnico — Fase 3: Balanceo Offline, Reloj Unificado, QoL y Mecánicas Cooperativas con Bots

> **Fase 3 — Auditoría y diseño técnico (sin cambios en `.cs` ni compilación todavía)**
> - **Proyecto editable:** `C:\Proyectos\TSO-Offline\FreeSO` (rama `dev-offline`, cierre de Fase 2E en commit `ababa81f4`)
> - **Referencia de solo lectura:** `C:\Proyectos\TSO-Offline\Simitone` (comparte motor `FSO.SimAntics`)
> - **Datos del juego (intocables):** `C:\Proyectos\TSO-Offline\Archivos-Juego`
> - **Principio rector:** Implementación **100 % en C#** (sin modificar archivos binarios `.iff`/BHAV) y controlada por `ArchiveConfiguration.IsSoloOffline` + `SoloOfflineConfig`, completamente reversible para preservar el modo multijugador privado.

---

## Resumen Ejecutivo

Con la Fase 2 cerrada (vecinos NPC autónomos, residentes reales en casas ajenas, priorización de *Group Meals*, libre albedrío opcional y diálogo de opciones `Solo`), esta auditoría traza el diseño técnico exacto para abordar los 4 bloques de la Fase 3 sin tocar ningún `.iff`/BHAV ni romper el determinismo cliente–servidor:

1. **Reloj offline unificado (`SoloOfflineClock`):** El reloj del solar (`VMClock`) ya se guarda en `.fsov`, pero se sobrescribe siempre con `TSOTime.FromUTC(DateTime.UtcNow)` al abrir cualquier solar (`LotContainer.ResyncTime()`), y el mapa de la ciudad + el HUD leen `DateTime.UtcNow` directamente al salir. Persistir un reloj simulado por mundo en `{ArchiveDataDirectory}/solo_clock.json` unifica Solar ↔ Mapa ↔ Reinicios sin afectar a ninguna tarea de `TaskServer` ni `CityServer`.
2. **Balanceo de ritmo (Amistades y Habilidades):** Toda relación pasa por un único punto (`VMRelationship.Execute`, que ya usa `VM.Tuning`), y el ritmo de habilidades se controla de forma segura y determinista vía `DynamicTuning` (`skillobjects.iff` tabla `8` y `global.iff` tabla `29`). Inyectar los multiplicadores de `SoloOfflineConfig` en memoria y replicarlos en caliente mediante `VMNetTuningCmd` evita cualquier desincronización cliente–servidor y respeta los topes máximos.
3. **Interacción personalizada `"Pedir comida (Group Meal)"`:** `VMNetInteractionCmd.Verify()` exige que la interacción exista en el `TTAB` del `.iff`, por lo que falsificarla fallaría. La solución limpia es inyectar una entrada con `CustomAction` en `UILotControl.Click` / `UIPieMenu` que envíe un nuevo comando dedicado `VMNetAskResidentFoodCmd` (`VMCommandType = 53`), procesado en `LotNpcManager.HandleAskForFood` con 4 respuestas naturales vía burbuja de chat (`VMNetChatCmd`).
4. **Trabajos y objetos cooperativos en solitario:** Los 3 solares de trabajo (`Robot Factory`, `Restaurant` camarero, `Nightclub`) ya arrancan con 1 solo jugador; el obstáculo real son la carga multitarea, los bonos de equipo y los requisitos de amigos/XP. En objetos cooperativos con EOD (`Paper Chase`, `Pizza Maker`, `Band`, `2-Person Maze`), los bots de `LotNpcManager` pueden sentarse en las estaciones reales y ser controlados desde C# aprovechando el flag ya existente `VMTSOAvatarFlags.SoloOfflineNpc`.

---

## A) Reloj offline unificado (Solar ↔ Mapa de la ciudad ↔ Reinicios)

### 1. Auditoría del código actual (rutas exactas, clases y líneas)

#### Fórmula base de tiempo (`TSOTime`)
- **`TSOClient/tso.common/Utils/TSOTime.cs` (L5–26)** — `TSOTime.FromUTC(DateTime time)`:
  - Convierte la hora UTC real a un ciclo de **2 horas reales = 24 horas simuladas** (`1 min sim = 5 s reales`, `1 h sim = 300 s reales`, ciclo total de `7200` s reales):
    ```csharp
    var cycle = (hour % 2 == 1) ? 3600 : 0;
    cycle += min * 60 + sec;
    return new Tuple<int, int, int>(cycle / 300, (cycle % 300) / 5, (cycle % 5) * 12 + ((ms * 12) / 1000));
    ```
  - `CityServer` **no** calcula, guarda ni envía la hora TSO en ningún paquete de red (`RequestClientSessionArchive` en `CityServer.cs:45–66` / `CityConnectionRegulator.cs:398` no incluye campos de hora).

#### Dónde muestran y renderizan la hora el cliente y el mapa
| Componente | Archivo y líneas | Comportamiento actual |
|---|---|---|
| Reloj HUD | `TSOClient/tso.client/UI/Panels/UIUCP.cs` (`Update`, L398–461) | Parte siempre de `TSOTime.FromUTC(DateTime.UtcNow)`. Solo si `Game.InLot` (`vm != null`) sustituye `hour`/`min` por `Game.vm.Context.Clock`. |
| Helper de hora | `TSOClient/tso.client/UI/Panels/UIUCP.cs` (`GetTime`, L896–912) | Prioridad: `FakeTimeOfDay.IsActive()` → `Game.InLot` (`vm.Context.Clock`) → `TSOTime.FromUTC(DateTime.UtcNow)`. |
| Iluminación del mapa | `TSOClient/tso.client/UI/Screens/CoreGameScreen.cs` (`Update`, L673–684) | Alimenta `CityRenderer.SetTimeOfDay(...)` con `vm.Context.Clock` dentro del solar y con `TSOTime.FromUTC(DateTime.UtcNow)` cuando `!InLot`. |
| Renderizado día/noche ciudad | `TSOClient/tso.client/Rendering/City/Terrain.cs` (`SetTimeOfDay`, L1168–1225) | Calcula luz ambiente (`TimeOfDayConfig.ColorFromTime`), posición solar/lunar, `SkyDome.Draw` (L1472) y luces de ventanas nocturnas (`biasTime < 0.25f \|\| biasTime > 0.75f`, L1968–1969). |
| Iluminación del solar | `TSOClient/tso.simantics/VMArchitecture.cs` (`SetTimeOfDay`, L155–195) | Lee `Context.Clock` y actualiza `WorldUI.OutsideColor`, `OutsideTime` y `OutsideSkyP` en cada tick (`L467`) y en `VM.LoadAsync` (`VM.cs:975`). |
| Audio ambiental nocturno | `TSOClient/tso.simantics/Engine/VMAmbientSound.cs` (`EvaluateAutoAmbience`, L284–300) | Evalúa `clock.Hours > 20 \|\| clock.Hours < 6`. |
| Pre-inicialización cliente | `TSOClient/tso.client/UI/Screens/CoreGameScreen.cs` (`InitializeLot`, L1221–1225) | Antes de recibir `VMStateSyncCmd`, pre-rellena `vm.Context.Clock.Hours/Minutes` con `TSOTime.FromUTC(DateTime.UtcNow)`. |

#### Ciclo de vida de `VMClock` y `LotContainer.ResyncTime()`
- **`TSOClient/tso.simantics/VMClock.cs` (L8–42, L73–109):**
  - Campos: `Ticks`, `MinuteFractions`, `TicksPerMinute` (`30 * 5 = 150` en TSO, inicializado en `VMContext.cs:69, 86–89`), `Minutes`, `Hours`, `DayOfMonth = 1`, `Month = 6`, `Year = 1997`, `FirePercent = 20000`, `UTCStart`.
  - En **`VM.InternalTick()` (`VM.cs:468–482`)**: solo llama a `Context.Clock.Tick()` cuando `SpeedMultiplier > 0`. En pausa se congela; en `2x` (`3`) y `3x` (`VMNetSetSpeedCmd.ULTRA_SPEED = 6`) avanza acelerado.
  - **Sí se persiste en `.fsov`:** `VMClockMarshal` (`TSOClient/tso.simantics/Marshals/VMContextMarshal.cs:41–94`) serializa todos los campos al guardar el solar (`SaveRing()`).
- **`TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs`:**
  - `ResyncTime()` (**L1230–1242**) envía `VMNetSetTimeCmd` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetSetTimeCmd.cs:12–21`) con `TSOTime.FromUTC(DateTime.UtcNow)`, reseteando `Hours`, `Minutes`, `MinuteFractions`, `UTCStart` y `Ticks = 0` (sin tocar `DayOfMonth`/`Month`/`Year`).
  - **Sitios de llamada de `ResyncTime()`:**
    1. **`RefreshLotState()` (L1079):** ejecutado incondicionalmente al abrir el solar (`ResetVM()` L983) y al salir de modo espectador (`TransitionFromSpectatorMode()` L1771), **incluso en `SoloOffline`**. Sobrescribe el reloj recién cargado desde `.fsov`.
    2. **`Run()` rama NO-`SoloOffline` (L1702):** cuando `skippedTimeMs > TIME_DILATION_SKIP_THRESHOLD_MS` (`5000 ms`). En la rama `if (soloOffline)` (L1658–1681), `skippedTimeMs` se pone a `0` **sin** llamar a `ResyncTime()`.
- **Horarios de NPCs (`LotNpcManager` / `NpcAutonomyBrain`):** leen exclusivamente `lot.Context.Clock?.Hours ?? 12` (`LotNpcManager.cs:217, 297–388`; `NpcAutonomyBrain.cs:30, 767, 849, 1015, 1135, 1185, 1400–1404`), por lo que se sincronizarán automáticamente.

#### Por qué ocurren exactamente los saltos de hora
1. **Dentro del solar en `SoloOffline`:** al no ejecutarse `ResyncTime()` durante el juego, `VMClock` avanza a `0x / 1x / 3x / 6x` y diverge de `DateTime.UtcNow`.
2. **Al salir al mapa de la ciudad:** `CoreGameScreen.CleanupLastWorld()` (`L833–899`) deja `vm = null` (`InLot == false`). En el siguiente frame, `UIUCP.Update()` y `CoreGameScreen.Update()` caen a `TSOTime.FromUTC(DateTime.UtcNow)`:
   - Si jugaste en `3x` → **salto brusco hacia atrás**.
   - Si pausaste → **salto brusco hacia delante**.
3. **Al entrar a otro solar (o reentrar tras >20 s):** `LotContainer.ResetVM()` → `RefreshLotState()` → `ResyncTime()` (L1079) pisa la hora del `.fsov` con `DateTime.UtcNow`.
4. **Caso borde de los 20 segundos (`LotContainer.Run()`, L1536–1551):** tras `AvatarLeave`, el solar sigue vivo `TimeToShutdown = TICKRATE * 20` (20 s reales). Como `UpdateSoloOfflineState()` mantiene `ClientCount <= 1` siendo cierto con `ClientCount == 0`, el solar sigue corriendo a la velocidad anterior (`0x`/`3x`/`6x`). Si vuelves a entrar antes de 20 s, el reloj vuelve a saltar al `VMClock` residual de ese solar.
5. **Al reiniciar el juego:** no existe ningún reloj mundial persistido en `fsoarchive.db` ni en archivos de ciudad/archivo.

#### Seguridad verificada: `TaskServer`, `JobMatchmaker` y `EventSystem`
Todas las tareas periódicas (`ArchiveConfigBuilder.cs:54–95`), `JobMatchmaker` (`JobMatchmaker.cs:53–140`), `VMOnlineJobsCall.IsJobAvailable` (`L48–49`), `EventSystem.TickEvents()` (`EventSystem.cs:44`) y el cálculo de edad/penalizaciones (`Epoch.Now` / `DateTime.UtcNow`) utilizan **tiempo real UTC**, nunca `TSOTime`:
- `prune_database` (`PruneDatabaseTask.cs:22–33`) — purga tickets, visitas (>14 días) y transacciones (>30 días).
- `bonus` (`BonusTask.cs:44–52`) — usa `LotVisitUtils.Midnight()`.
- `job_balance` (`JobBalanceTask.cs:100`) — días UTC desde Unix epoch.
- `neighborhood_tick` (`NeighborhoodsTask.cs:25` / `Neighborhoods.cs:170–173`) — fechas reales mensuales/semanales.
- `birthday_gift` (`BirthdayGiftTask.cs:48`) — `Epoch.Now` vs `avatar.date`.

**Conclusión crítica:** **NO** se debe alterar `Epoch.Now` ni `DateTime.UtcNow` globales; únicamente la fuente del reloj simulado (`TSOTime`/`VMClock`) para HUD, cielo del mapa, solares y horarios NPC.

### 2. Diseño propuesto: `SoloOfflineClock` + persistencia en `{ArchiveDataDirectory}/solo_clock.json`

#### Por qué `{ArchiveDataDirectory}/solo_clock.json`
- `archiveConfig.json` (`ClientArchiveConfiguration`) es **global por usuario** (`FSOEnvironment.UserDir`), mientras que cada partida/ciudad tiene su propio `ArchiveDataDirectory` (`fsoarchive.db`, `Lots/`, `events.json`).
- Guardar un JSON ligero en `{ArchiveDataDirectory}/solo_clock.json` mantiene el reloj independiente por ciudad/guardado y **no modifica el esquema SQLite** de `fsoarchive.db`.
- `EmbeddedServer` ejecuta `tso.client`, `CityServer` y `LotServer` en el mismo proceso, por lo que pueden compartir una única instancia estática/singleton thread-safe en `tso.common`.

#### Nueva clase `TSOClient/tso.common/Utils/SoloOfflineClock.cs`
- **Estado persistido (`solo_clock.json`):**
  ```json
  {
    "cycleSeconds": 3600.0,
    "dayOfMonth": 1,
    "month": 6,
    "year": 1997,
    "lastSavedUtcTicks": 639337690000000000
  }
  ```
  - `CycleSeconds` en `[0.0, 7200.0)`: representa el segundo dentro del ciclo de 2 horas reales (= 24 h sim). Conversión exacta:
    - `Hours = (int)(CycleSeconds / 300.0)`
    - `Minutes = (int)((CycleSeconds % 300.0) / 5.0)`
    - `Seconds = (int)((CycleSeconds % 5.0) * 12.0)`
- **Estado en memoria (protegido con `lock`):**
  - `bool IsInitialized`
  - `bool IsLotAuthoritative` (true mientras haya un solar activo con `ClientCount >= 1`)
  - `double _anchorCycleSeconds` + `long _anchorTimestamp` (`Stopwatch.GetTimestamp()`)
  - `DayOfMonth`, `Month`, `Year`
- **Comportamiento entre sesiones y transiciones:**
  1. **Arranque (`ToolRunServer.CommonInit` / `EmbeddedServer.Start`):** si `IsSoloOffline`, llama a `SoloOfflineClock.Initialize(config.ArchiveDataDirectory)`:
     - Si existe `solo_clock.json`, carga `CycleSeconds` y fecha → **mientras el juego estuvo cerrado, el tiempo simulado queda congelado en la última hora guardada**.
     - Si no existe todavía, inicializa desde `TSOTime.FromUTC(DateTime.UtcNow)` y lo guarda.
  2. **Dentro de un solar (`LotContainer`, `ClientCount >= 1`):** `LotContainer` es la autoridad temporal. Cada ~1 s real (o en `ChangeSpeed`, `AvatarLeave`, `Shutdown` y `SaveRing`), llama a `SoloOfflineClock.SyncFromLotClock(Lot.Context.Clock)` (que actualiza `CycleSeconds`, fecha y marca dirty para guardado periódico cada ~30 s e inmediato al salir/cerrar).
  3. **En el mapa de la ciudad (`!IsLotAuthoritative`):** `SoloOfflineClock.GetCurrentTsoTime()` avanza suavemente a **1x** desde `_anchorCycleSeconds` usando `Stopwatch` (nunca `DateTime.UtcNow`), evitando cualquier salto al salir del solar.
  4. **Al abrir cualquier solar (`LotContainer.ResyncTime()`, incluyendo `JobLot` y salida de espectador):** si `IsSoloOffline && EnableUnifiedClock`, toma `(hours, minutes, seconds, day, month, year)` de `SoloOfflineClock.GetCurrentTsoTime()` en vez de `TSOTime.FromUTC(DateTime.UtcNow)` y los aplica vía `VMNetSetTimeCmd` (extendiendo opcionalmente `VMNetSetTimeCmd` o sincronizando fecha en `ResetVM()` si aún no hay clientes).
  5. **Fix del caso borde de los 20 s:** cuando `ClientCount` pasa a `0` en `LotContainer.AvatarLeave`, llamar a `SoloOfflineClock.SyncFromLotClock(...)` + `Save()`, liberar `IsLotAuthoritative` y forzar `SpeedMultiplier = 1` (o si el jugador reentra durante esos 20 s, resincronizar el `VMClock` desde `SoloOfflineClock`).
  6. **Cliente (`UIUCP.cs`, `CoreGameScreen.cs`):**
     - En `UIUCP.Update()` (L400–417), `UIUCP.GetTime()` (L896–912), `CoreGameScreen.Update()` (L680–684) y `CoreGameScreen.InitializeLot()` (L1221–1225): si `FSOFacade.Controller?.ActiveServerConfig?.IsSoloOffline == true && SoloOffline.EnableUnifiedClock && SoloOfflineClock.IsInitialized`, consultar `SoloOfflineClock.GetCurrentTsoTime()`; en caso contrario (multijugador), mantener exactamente `TSOTime.FromUTC(DateTime.UtcNow)`.
  7. **Cierre limpio:** guardar `solo_clock.json` de forma atómica (`.tmp` + `File.Replace`/`Move`) en `LotContainer.Shutdown()` y `EmbeddedServer.Shutdown()`.
- **Toggle reversible:** nuevo campo `EnableUnifiedClock = true` en `SoloOfflineConfig`.

---

## B) Balanceo del ritmo offline (Amistades y Habilidades)

### 1. Auditoría del código actual

#### Relaciones (`fso_relationships` y `VMRelationship`)
- **Punto único de cálculo en `tso.simantics`:** **`VMRelationship.Execute`** (`TSOClient/tso.simantics/Primitives/VMRelationship.cs:11–143`, registrado en `VMContext.cs:249–261`). `VMExpression` y `VMSetToNext` no modifican relaciones; `VMGenericTSOCall` solo las limpia en `FSOClearStackObjRelationships` (L384–386).
- **Almacenamiento y límites:**
  - `VMEntity.MeToPersist` (`Dictionary<uint, List<short>>`, `VMEntity.cs:91`): índice `0` = **STR** (diaria), índice `1` = **LTR** (largo plazo).
  - En **`SetMode == 2`** (delta aditivo usado por BHAVs sociales, **L123, L136–138**):
    ```csharp
    var diffMultiplier = context.VM.Tuning?.GetTuning("category_mul", 0, context.VM.TSOState.PropertyCategory) ?? 1f;
    // ...
    relToTarg[operand.RelVar] += (short)(value * diffMultiplier);
    relToTarg[operand.RelVar] = operand.FSONeverClamp ? relToTarg[operand.RelVar] : Math.Max((short)-100, Math.Min((short)100, relToTarg[operand.RelVar]));
    ```
  - **Cuidado:** `diffMultiplier` actual escala **tanto** deltas positivos como negativos, y `(short)(value * diffMultiplier)` trunca a entero.
- **Persistencia:** `obj1.ChangedRels.Add(targId)` → `LotContainer.SaveAvatar()` (L2295–2315) → `BatchRelationshipSave()` (L2282–2293) → `SqlRelationships.UpdateMany()` (`fso_relationships`, `SqlRelationships.cs:42–78`), disparado cada 60 s reales en `SoloOffline` (L1364, 1596–1601) y al salir (`KillTimeout == 1`).
- **Decaimiento de relaciones:** **NO existe** decaimiento en servidor ni en `TaskServer` (`DBRequestType.CallDecayRelationships` solo es un enum legado sin implementación; `PruneDatabaseTask` no toca `fso_relationships`).
- **Riesgo de desincronización:** `VMRelationship.Execute` corre en *lockstep* en servidor y cliente. `tso.simantics` **no** debe leer `SoloOfflineConfig` directamente; cualquier multiplicador debe llegar vía **`VM.Tuning` (`DynamicTuning`)**, que se serializa en `VMMarshal` al entrar (`VMMarshal.cs:43, 111, 171–172`) y se difunde en caliente mediante `VMNetTuningCmd` (`VMNetTuningCmd.cs:7–36`).

#### Habilidades (`skillobjects.otf`, `EventGenerator`, `VMAvatar`)
- **Capa BHAV / `DynamicTuning` (la correcta y segura):**
  - `VMMemory.GetTuningVariable` (`VMMemory.cs:370–421`) consulta `VMEntityTuning` (`VMEntityTuning.cs:10–37`) antes de caer al `.iff`/`.otf`. Offsets: local `+4096`, semiglobal `+8192`, global `+256`.
  - Tablas clave de `TSOClient/FSO.Content.TSO/Content/Patch/Tuning/skillobjects.otf`:
    - **Tabla `8200` (offset `8`):** `Tuning - Skill Levels Timing` — segundos por nivel `0..10` (`400, 800, ..., 4000`, `10.99 = 7800`).
    - **Tabla `8192` (offset `0`):** `Base Speed % = 10`, `Payout Object Penalty = -8000`, `Max Total Bonus = 99`, `Skill Lot Multiplier = 120`.
    - **Tabla `8198` (offset `6`):** `Skill Add Pal Eff - non-payout` (`0 pals = 0`, `1 = 12`, `2 = 12`, `3 = 22`, `4 = 22`, `5 = 7`).
    - **Tabla `8197` (offset `5`):** `Skill Add Station Eff - non-payout` (`1..5 = +3` cada una).
    - **Tabla `8196` (offset `4`):** `Tuning - Payout` (`key 4` = `Multiplier for Max group = 22`, `key 6` = `Money Lot Multiplier = 100`).
    - **Tabla `8207` (offset `15`):** `solo job bonus` (actualizada por `JobBalanceTask.cs:153–163`).
  - **Tabla global `global.iff` `29` (`256 + 29`), índice `1`:** base `800` (ritmo por encima de nivel 10).
- **Por qué NO usar `VMAvatar.SkillGameplayMul` ni multiplicar `delta` en `VMAvatar.SetPersonData` (`L831–840, 944–966`):**
  1. `SkillGameplayMul` devuelve `int` (sin soporte limpio para valores decimales ni ajuste por tipo).
  2. `VMAvatar.SetPersonData` **no** aplica clamp a `1000`/`2000`, pudiendo sobrepasar topes BHAV.
  3. `SkillGameplayMul` también escala los pagos en `VMTransferFunds.cs:186–204` (mezclando habilidades con economía).
  - En cambio, dividir los tiempos de `skillobjects.iff` tabla `8` y `global.iff` tabla `29` (como ya hace `EventGenerator.cs:145–177`) respeta los topes BHAV, no altera pagos y actualiza automáticamente el cartel `Speed: X%` en `UIHeadlineRenderer.ProcessSkill()` (`L101–116`).
- **Relación con `EventConfig` (`events.json`):** `ToolRunServer.CommonInit` (`L146–159`) llama **una sola vez al arranque** a `EventGenerator.GenerateEvents` (`FSO.Server/Utils/EventGenerator.cs:141–334`), que escribe filas en `fso_tuning` con `owner_id = 2`.
- **Bloqueos y degradación:** `SkillLock = 20 + age / 7` (`LotContainer.cs:2378`), `VMNetSkillLockCmd.cs:22–40` y degradación BHAV vía objeto `0x534564D5` (`jobdegrade.otf`).
- **Hallazgo clave para ascensos en trabajos (`IncomingFriends`):** `VMAvatar.GetPersonData` (`VMAvatar.cs:813–816`) cuenta amigos entrantes como:
  ```csharp
  MeToPersist.Count(x => x.Key < 16777216 && x.Value.Count > 1 && x.Value[1] >= 60)
  ```
  Los vecinos de `SoloNpcSeeder` **sí cuentan**, pero `NpcCatalogSize` vale `8` por defecto (máx. `16` en `SoloNpcSeeder.cs:100`), insuficiente para el requisito de `15` amigos en Grado 10 salvo que el jugador amplíe el catálogo (p. ej. a `15–16`), sume residentes reales o use `speedyJobProgression` en `events.json`.

### 2. Diseño propuesto (`SoloOfflineConfig` + replicación vía `VMNetTuningCmd`)

#### Nuevas opciones en `TSOClient/tso.common/SoloOfflineConfig.cs` (y `Clone()`)
| Propiedad JSON | Tipo | Default | Opciones sugeridas en UI `Solo` |
|---|---|---|---|
| `enableUnifiedClock` (`EnableUnifiedClock`) | `bool` | `true` | Activado / Desactivado |
| `relationshipGainMultiplier` (`RelationshipGainMultiplier`) | `float` | `1.0f` | Cíclico: `1x` (TSO) → `2x` (Sims 1) → `3x` (Rápido) |
| `skillSpeedMultiplier` (`SkillSpeedMultiplier`) | `float` | `1.0f` | Cíclico: `1x` (TSO) → `2x` (Sims 1) → `3x` (Rápido) |
| `removeSoloSkillPenalty` (`RemoveSoloSkillPenalty`) | `bool` | `true` | Activado / Desactivado |

*(Nota de precedencia con `events.json`: para evitar una doble multiplicación accidental —p. ej. `events.json` con `skillSpeed = 5` × `SoloOffline` con `3x` = `15x`—, la UI debe indicar claramente si `events.json` ya aplica una escala base. En `BuildEffectiveTuning()`, el overlay `SoloOffline` aplicará la escala **sobre el valor base de `events.json` si `SkillSpeedMultiplier != 1.0f`**, o de forma segura con suelo mínimo `>= 1` y opción de documentar `1x` como "usar base actual / `events.json`". Si `events.json` ya puso `singleplayerPenalty = 0`, `RemoveSoloSkillPenalty` detecta que el bonus ya está trasladado al slot `0 pals` para no duplicarlo.)*

#### Propagación determinista en caliente (0 desincronización)
1. **`LotContainer` (`TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs`):**
   - Guardar la lista base de BD (`_baseTuningEntries`) al construir el solar y dentro de `UpdateTuning(IEnumerable<DynTuningEntry>)` (`L1217–1228`).
   - Nuevo helper `BuildEffectiveTuning()` que clona `_baseTuningEntries` y superpone en memoria (sin ensuciar SQLite):
     - `("solo_offline", table: 0, key: 0)` = `RelationshipGainMultiplier` (acotado a `[0.5f, 5.0f]`).
     - Si `SkillSpeedMultiplier != 1.0f`: divide los valores actuales de `skillobjects.iff` tabla `8` (keys `0..10`) y `global.iff` tabla `29` (key `1`) entre `SkillSpeedMultiplier`, con suelo `>= 1` (usando los defaults de `skillobjects.otf` / `800` si no hay fila en BD).
     - Si `RemoveSoloSkillPenalty == true` y no existe ya bonus en `skillobjects.iff` tabla `6` key `0`: replica el cálculo de `EventGenerator.cs:195–248` (mueve el bonus de grupo a `0 pals` e `income_mul 0 1`).
   - Añadir `"solo_offline"` a `LotContainer.JobTuningFilter` (`L223–229`).
   - En `UpdateSoloOfflineState()` (que ya vigila cambios de `Config.Archive.SoloOffline` en cada frame), comprobar una firma cacheada `(RelationshipGainMultiplier, SkillSpeedMultiplier, RemoveSoloSkillPenalty)`: si cambió desde el diálogo `Solo`, ejecutar:
     ```csharp
     Lot.ForwardCommand(new VMNetTuningCmd { Tuning = BuildEffectiveTuning() });
     ```
     El servidor y el cliente actualizan `vm.Tuning` y `VMEntityTuning` en el **exactamente mismo tick**.
2. **`VMRelationship.Execute` (`TSOClient/tso.simantics/Primitives/VMRelationship.cs:122–139`):**
   - Mantener intacto `category_mul` para ambos signos.
   - Aplicar el multiplicador `solo_offline` **únicamente a ganancias positivas entre avatares sobre STR/LTR** (`operand.SetMode == 2 && value > 0 && operand.RelVar <= 1 && obj1 is VMAvatar && obj2 is VMAvatar`):
     ```csharp
     float soloRelMul = context.VM.Tuning?.GetTuning("solo_offline", 0, 0) ?? 1f;
     int scaled = (soloRelMul != 1f && value > 0 && operand.RelVar <= 1 && obj1 is VMAvatar && obj2 is VMAvatar)
         ? Math.Max(1, (int)Math.Round(value * diffMultiplier * soloRelMul))
         : (int)(value * diffMultiplier);
     relToTarg[operand.RelVar] += (short)scaled;
     ```
   - Clamp estricto `[-100, 100]` salvo `operand.FSONeverClamp`. Las pérdidas por interacciones negativas (`value < 0`) nunca se amplifican.
3. **`UISoloOfflineOptionsDialog` (`TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs`):**
   - Ampliar la altura del diálogo y añadir filas compactas: botón cíclico **Amistades (`1x` / `2x` / `3x`)**, botón cíclico **Habilidades (`1x` / `2x` / `3x`)**, checkbox **Reloj unificado** y checkbox **Sin penalización solo en habilidades**.

---

## C) Interacción personalizada `"Ask for food"` / `"Pedir comida (Group Meal)"` para residentes reales

### 1. Auditoría del menú radial y por qué NO falsificar `VMNetInteractionCmd`
- **Flujo actual:**
  - Hover: `UILotControl.Update()` (`L715–724`) llama a `obj.GetPieMenu(vm, ActiveEntity, false, true)`.
  - Clic: `UILotControl.Click()` (`L479–595`) resuelve el líder multitile (`L527`), llama a `obj.GetPieMenu(...)` (**L567**) y abre `new UIPieMenu(menu, obj, ActiveEntity, this)`.
  - Menú: `VMEntity.GetPieMenu` (`VMEntity.cs:991–1052`) y `VMPieMenuInteraction` (`L1848–1865`).
  - Árbol y clic: `UIPieMenu` ctor (`UIPieMenu.cs:48–140`, divide por `'/'` en submenús y soporta `;N` para color resaltado) y `PieButtonClick()` (`L331–410`). `UIPieMenuItem` (`L425–436`) copia `ID`, `Param0`, `Global`, `ColorMod`, `Name`.
- **Bloqueo si se intenta reusar `VMNetInteractionCmd`:**
  - `VMNetInteractionCmd.Verify()` (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetInteractionCmd.cs:34–61`) llama a `callee.GetPieMenuForInteraction(vm, caller, Interaction, Global, false)` (**L57**), que busca estrictamente el índice en `TreeTable.InteractionByIndex` del `.iff`. Cualquier ID sintético falla `Verify()` y es descartado por `VMServerDriver`.

### 2. Lo que la Fase 2E ya dejó listo en servidor
- **`LotNpcManager.cs`:** `ActiveNpcRecord.IsLotResident` (L73), `BeginSpawnNextResidentNpc()` (L814–1138) con permisos reales (`Roommate..Owner`) y flag `VMTSOAvatarFlags.SoloOfflineNpc = 32` (`VMTSOAvatarState.cs:137`).
- **`NpcAutonomyBrain.cs`:** `HasOtherActiveSimsOnLot` (L1413–1423), `IsCookingOrFoodObject` (L1425–1443), `GetResidentGroupMealMultiplier` (L1445–1459), `GetObjectSearchText` (L1593–1600), `IsAvatarIdle` (L218–233), `IsBlockedOrEodObject` (L1774–1788) y el patrón de snapshot/restore de `RandomSeed`/`TempRegisters`/`TempXL`/`HideInteraction` (L422–477).
- **Hueco actual:** no existe aún un método bajo demanda para comprobar comida ya lista, buscar electrodomésticos de cocina y ordenar a un residente concreto que cocine un *Group Meal*.

### 3. Arquitectura limpia 100 % en C# (cero edición de `.iff`)

#### Paso 1 — Inyección en el menú radial del cliente
- Añadir `public Action CustomAction;` opcional en `VMPieMenuInteraction` (`VMEntity.cs:1848`) y en `UIPieMenuItem` (`UIPieMenu.cs:425`), copiándola en el constructor de `UIPieMenu` (`L122–130`).
- En `UIPieMenu.PieButtonClick()` (`L340`), dentro del `else` de `!action.Category`:
  ```csharp
  if (action.CustomAction != null)
  {
      action.CustomAction();
      HITVM.Get().PlaySoundEvent(UISounds.QueueAdd);
      m_Parent.ClosePie();
      return;
  }
  ```
- En `UILotControl.Click()` (`L567`, justo tras `obj.GetPieMenu(...)`), comprobar las 4 condiciones de elegibilidad:
  1. `vm?.TSOState?.Flags.HasFlag(VMTSOLotStateFlags.SoloOffline) == true` y no estar en modo espectador.
  2. `obj is VMAvatar targetAva && targetAva != ActiveEntity && targetAva.PersistID != 0 && !targetAva.Dead && targetAva.KillTimeout == -1`.
  3. El objetivo es un residente NPC real (no un visitante genérico):
     ```csharp
     var targetState = targetAva.TSOState as VMTSOAvatarState;
     bool targetIsResidentNpc = targetState != null
         && targetState.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc)
         && targetState.Permissions >= VMTSOAvatarPermissions.Roommate
         && targetState.Permissions <= VMTSOAvatarPermissions.Owner;
     ```
  4. El jugador humano está **visitando una casa ajena**:
     > **Trampa verificada:** NO comprobar `caller.Permissions == Visitor`, porque en `LotContainer.GetAvatarPermissions()` (`L2487`) un avatar con `moderation_level > 0` recibe `Admin` incluso en solares ajenos. Comprobar siempre por `PersistID`:
     ```csharp
     uint myUid = ActiveEntity.PersistID;
     bool callerIsLotResident = (vm.TSOState.OwnerID == myUid) || vm.TSOState.Roommates.Contains(myUid);
     ```
  - Si se cumplen las 4, añadir a `menu` la entrada `"Pedir comida (Group Meal);1"` (o submenú `"Ask for Food/Group Meal"`) cuyo `CustomAction` envíe `vm.SendCommand(new VMNetAskResidentFoodCmd { TargetResidentUID = targetAva.PersistID })`.

#### Paso 2 — Nuevo comando dedicado `VMNetAskResidentFoodCmd`
Siguiendo el patrón exacto de `VMNetLeaveBuildBuyCmd` y `VMNetSetSpeedCmd`:
- Registrar `AskResidentFood = 53` en `VMCommandType` y `CmdMap` dentro de `TSOClient/tso.simantics/NetPlay/Model/VMNetCommand.cs`.
- Añadir `SoloOfflineAskFood` a `VMEventType` en `TSOClient/tso.simantics/VM.cs` (`L1119–1128`).
- `VMServerDriver.HandleMessage()` (`L652`) sobrescribe autoritativamente `ActorUID = client.PersistID`.
- `Verify(VM vm, VMAvatar caller)`: comprueba `SoloOffline`, `caller != null`, `!Spectator`, `TargetResidentUID != 0`, `TargetResidentUID != caller.PersistID`, y que el target exista con `SoloOfflineNpc` y permisos `Roommate..Owner`.
- `Execute(VM vm, VMAvatar caller)`: llama a `vm.SignalGenericVMEvt(VMEventType.SoloOfflineAskFood, this)` (en cliente, que no se suscribe, es un no-op determinista).

#### Paso 3 — Ejecución en servidor (`LotContainer` → `LotNpcManager.HandleAskForFood`)
- En `LotContainer.Lot_OnGenericVMEvent()` (`L1158–1170`), encolar en `LotThreadActions` (se drena en `LotContainer.Run()` L1627–1641, **fuera** de `VMNetDriver.InternalTick`):
  ```csharp
  else if (type == VMEventType.SoloOfflineAskFood && data is VMNetAskResidentFoodCmd foodCmd)
  {
      lock (LotThreadActions)
      {
          LotThreadActions.Enqueue(() => NpcManager?.HandleAskForFood(Lot, foodCmd.ActorUID, foodCmd.TargetResidentUID));
      }
  }
  ```
- En `LotNpcManager.HandleAskForFood(lot, callerUid, targetResidentUid)`:
  - Validar que `_activeNpcs.TryGetValue(targetResidentUid, out var rec) && rec.IsLotResident && !rec.LeaveRequested` y aplicar un cooldown anti-spam por residente (~8–10 s sim).
  - Envolver todo escaneo de `GetPieMenu` / `CheckAction` con snapshot/restore de `RandomSeed`, `TempRegisters`, `TempXL` y `HideInteraction`.
  - **Árbol de 4 respuestas:**
    1. **Ocupado / ya cocinando:** si el residente está durmiendo (`SleepState > 0`), en interacción social o ya en un objeto de cocina → responder educadamente que está cocinando/ocupado. Si está en una acción ociosa trivial (sentado, viendo TV), opcionalmente cancelarla con `VMNetInteractionCancelCmd` para atender al invitado.
    2. **Ya hay comida lista en el solar:** escanear `VMGameObject`s (excluyendo neveras, estufas, hornos, microondas, parrillas, fregaderos y basura) usando `obj.GetPieMenu(lot, humanCaller, false, false)` buscando acciones comestibles (`"grab a plate"`, `"take a plate"`, `"eat"`, `"have a plate"`, `"serve yourself"`, excluyendo `"clean"`/`"throw"`/`"dispose"`/`"wash"`). Si existe, avisar de que ya hay comida preparada.
    3. **Sin nevera/estufa/encimera o sin interacción *Group Meal*:** escanear priorizando neveras (`fridge`/`refrigerator`) y luego parrillas/buffets (`grill`/`bbq`/`buffet`) con `obj.GetPieMenu(lot, resident, false, false)` buscando `"group meal"`, `"serve meal"`, `"serve breakfast"`, `"serve lunch"`, `"serve dinner"`, `"serve food"`, `"family meal"` o `"serve"` (excluyendo `"single"`, `"quick"`, `"snack"`, `"clean"`, `"restock"`, `"throw"`). Si no aparece ninguna opción válida, comprobar si falta nevera, estufa/horno o encimera para dar un mensaje preciso y educado.
    4. **Acepta y va a cocinar:** actualizar `rec.IdleSinceSimTick = -1`, `rec.NextDecisionSimTick = _simTicksElapsed + 300`, `rec.PendingTargetLeaderObjId = leaderId`, enviar burbuja de confirmación y despachar `VMNetInteractionCmd` al electrodoméstico con `ActorUID = resident.PersistID`.

#### Mecanismo de feedback recomendado
- **`VMNetChatCmd`** (`TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetChatCmd.cs:215–265`):
  ```csharp
  lot.ForwardCommand(new VMNetChatCmd
  {
      ActorUID = resident.PersistID,
      ChannelID = 0,
      Message = message,
      Verified = true
  });
  ```
  - **Ventajas:** genera un globo de diálogo flotante (`UIChatBalloon`) sobre la cabeza del residente, hace que los Sims cercanos giren la cabeza (`UpdateTalkingHeadSeek`), queda en el historial del chat, no bloquea al jugador y no produce efectos secundarios en BD ni logs de servidor. (Frente a `VMGenericDialogCommand`/`UIAlert`, que interrumpe con una ventana modal.)

---

## D) Trabajos y objetos cooperativos en solitario

### 1. Solares de trabajo (`JobLot`): qué ocurre hoy con 1 solo jugador

Flujo común: `VMOnlineJobsCall` (`L14–92`) → `JoinLotHandler` (`L48–70`) → `LotAllocations` (`L153–181`) → `JobMatchmaker` (`L19–38, 53–138`; `JobPlayerLimit = {4,4,4,4,4}`, sin mínimo) → `LotHost.TryAcceptClaim` (`L278–293`) → `LotContainer` (`JobLot = true`, `ShardId = 0`, `JobTuningFilter`, `BlueprintReset`).

> **Nota técnica importante:** `LotNpcManager.CanOperateOnLot()` (`LotNpcManager.cs:193`) bloquea hoy `_isJobLot` y `_isTransientLot`. Además, en `JobLot`, `LotContext.ShardId == 0` y `_lotPersist.lot_id` es el `lotTypeID` empaquetado (`0x201+`, sin fila real en `fso_lots`). Habilitar bots en un `JobLot` requiere usar el `shard_id` del jugador (`1`), omitir `da.Lots.Get(_context.DbId)` y asignar al bot los campos `OnlineJobID`, `OnlineJobGrade` y `OnlineJobStatusFlags = 1` en `VMNetAvatarPersistState`.

| Solar de trabajo | EODs | NPCs nativos del `.iff` | ¿Funciona solo hoy? | Fricción real en solitario |
|---|---|---|---|---|
| **Fábrica de robots (`job_type = 1`)** | Ninguno (100 % BHAV/IFF) | No | **Sí** | Alta carga multitarea (activar puestos + diagnosticar → coger herramienta → reparar). Requisitos de `IncomingFriends` (`0..15`) y `+2 XP`/ronda. |
| **Restaurante Camarero (`job_type = 2`)** | Ninguno (100 % BHAV/IFF) | **Sí**: clientes (`oj-rest-patron`), chefs (`oj-rest-npc-chef`) y ayudante (`oj-rest-npc-busboy`) | **Sí** | En grados altos baja la paciencia del cliente (`tPatronMotiveBailLevel`: `-90 → -60 → -30` en `oj-rest-patron.otf`). Mismos requisitos de amigos/XP. |
| **Restaurante Cocinero (`job_type = 3`)** | — | — | **No (desactivado en FreeSO)** | Excluido explícitamente en `VMOnlineJobsCall.cs:38, 49` y `JoinLotHandler.cs:65–67`. |
| **Club Nocturno DJ / Dancer (`job_type = 4 / 5`)** | 4 plugins: `VMEODNightclubControllerPlugin`, `VMEODNCDanceFloorPlugin`, `VMEODDancePlatformPlugin`, `VMEODDJStationPlugin` | **Sí**: bailarines de pista (`oj-nc-npc-dancer`) y stand-ins (`oj-nc-npc-standins`) | **Sí** | Cada pareja `GroupID` (`0..3`) une 1 cabina DJ + 1 tarima de baile. Solo, se pierde el bonus de equipo `AllBonus` y el pago completo en pareja. |

### 2. Objetos cooperativos en solares de jugador y cómo integrarlos con bots en C#

#### Base común en `VMEODHost` / `VMEODServer` (desbloquea todos los EOD cooperativos)
1. **Conexión nativa sin tocar `.iff`:** enviar un bot con `VMNetInteractionCmd` hacia una estación EOD ejecuta `VMInvokePlugin` (`VMInvokePlugin.cs:60–112`) y registra un `VMEODClient` real en `VMEODHost` (`VMEODHost.cs:40–71`) conservando el 100 % de las animaciones `.iff`.
2. **Detección de bots sin dependencias circulares:** `VMTSOAvatarFlags.SoloOfflineNpc = 32` ya existe en `tso.simantics`, así que cualquier `VMEODHandler` reconoce clientes bot comprobando `client.Avatar?.AvatarState?.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc) == true`.
3. **Mensajes seguros:** `VMNetEODMessageCmd.Execute()` (`L16–25`) filtra por `caller.PersistID == vm.MyUID`, por lo que los mensajes UI enviados al bot son ignorados por el cliente humano. El servidor puede despachar acciones bot llamando a `vm.EODHost.Deliver(...)` o directamente al método handler dentro de `Tick()`.
4. **Ajustes necesarios en `LotNpcManager` / `NpcAutonomyBrain`:**
   - Eximir a los bots asignados a una sesión cooperativa de `HandleReactiveState()` (`NpcAutonomyBrain.cs:306–374`: auto-desconexión de `EODConnection` y stuck watchdog).
   - Permitir invocar bots auxiliares temporales cuando un objeto necesite 3 compañeros (superando `MaxNpcsOnResidentialLot = 2`), y liberarlos limpiamente en `OnDisconnection`.

#### Análisis por objeto cooperativo
- **8 objetos de habilidad/dinero no-EOD (Caballete, Máquina de escribir, Pizarra, Gnomos, Química, Conservas, Telemarketing, Piñata):**
  - Ninguno usa `VMInvokePlugin`, por lo que no están bloqueados por `IsBlockedOrEodObject`.
  - Los bots de `LotNpcManager` son entidades `Person` reales con relaciones en `MeToPersist`: **cuentan nativamente** en los bonos de `skillobjects.otf` (`8198`, `8202`, `8203`).
  - **Mejora C#:** sesgo de *activity mirroring* (si el humano usa una estación, los bots libres priorizan estaciones vacías del mismo tipo) y permitir que los bots **vendan o limpien sus propias obras terminadas** (hoy `DisallowedAutonomousTerms` bloquea `"sell"` en `NpcAutonomyBrain.cs:96–99`, lo que dejaría estaciones ocupadas).
- **Code Cracker / Paper Chase (`0xca418206`, 3 jugadores):**
  - `VMEODPaperChasePlugin.cs` (`EODLobby(3)`, sin timeout; solo recibe `"paperchase_chooseletter"` con `"1"`, `"2"` o `"3"`).
  - **Bot AI:** solver Mastermind sobre `{1,2,3}^3` (27 combinaciones) filtrado por pistas previas (`PreviousMatches`), esperando a que el humano elija primero o coordinándose en 1–2 s.
- **Pizzería (`0xea47ae39`, 4 jugadores):**
  - `VMEODPizzaMakerPlugin.cs` (`Players[4]`, `RingPhone` a `Players[1]`, evento `"ingredient"` con `"0".."2"`).
  - **Bot AI:** en estado `Contribution`, tras 2–4 s (preferiblemente después del humano), los 3 bots inspeccionan las manos para elegir cartas del mismo tamaño (`Small/Medium/Large`) e ingredientes complementarios (`Dough/Sauce/Cheese` + extra) maximizando pizzas válidas/bonus. El teléfono en `Players[1]` funciona nativamente con un avatar bot.
- **Laberinto 2P (`0x4A245A22`, 2 jugadores asimétricos):**
  - `VMEODTwoPersonJobObjectMazePlugin.cs` (`LogicPlayer` ve mapa completo 8×36; `CharismaPlayer` ve 1 casilla y envía `TSOMaze_Button_Click`).
  - **Bot AI:**
    - *Si Humano = Logic, Bot = Charisma:* el bot avanza por `SolutionPath` a ritmo humano (1 paso cada 1,5–3 s) y opcionalmente obedece comandos simples por chat (`n/s/e/w`, `north/south/east/west`).
    - *Si Humano = Charisma, Bot = Logic:* el bot lee `CharismaPlayerOrigin` + `GetPathFromOriginToExit(...)` y **guía al humano mediante burbujas de chat (`VMNetChatCmd`)** (*"North 3, then East 2"*).
  - **Bug upstream detectado (debe corregirse):** en `VMEODTwoPersonJobObjectMazePlugin.OnConnection()` (`L161–162`), si los dos jugadores entran por primera vez antes de que `Waiting_For_Player` haya ejecutado `Reset()`, `MazeGenerated` es `false` y el estado `Ready` (`L109–118`) llama a `Server.Shutdown()`. Basta asegurar que `Reset()` se llame al crear el plugin o antes de entrar a `Ready`. *(También verificar si el payout de `jobobject2person.piff` dispara correctamente `IncomeObjectsMaze`.)*
- **Banda / Jam Session (`0x8ADFC7A2`, 4 jugadores):**
  - `VMEODBandPlugin.cs` (`EODLobby(4)`, `Band_Note`, `Band_Decision` RockOn/SellOut).
  - **Bot AI:** los 3 bots tocan sus notas (`(note - 1) / 2 == botSlot`) con un retardo humano (~0,6–1,4 s) y en `Intermission` **copian el voto del humano** para darle control total sobre seguir o cobrar.
  - **Riesgo crítico de sincronización con velocidades:** `VMEODBandPlugin.SequenceTimer` (`L40, 355`) y `UIBandEOD.SequenceNoteTimer` (`L145`) usan `System.Timers.Timer` de **reloj real** (1500 ms/nota), mientras `UITimer` cuenta ticks de simulación (`30 ticks/s`). En `2x`/`3x` o pausa se desincronizan. **Mitigación:** forzar/bloquear `SpeedMultiplier = 1` mientras el humano esté conectado al EOD de Banda.

### 3. Evaluación comparativa de viabilidad y esfuerzo (100 % C#)

| Trabajo / Objeto | Viabilidad C# puro | Esfuerzo | Riesgo de acoplamiento BHAV/EOD | Recomendación |
|---|---|---|---|---|
| **Caballetes y 8 objetos de dinero/habilidad** | **Alta (nativa)** | **Bajo** | Bajo (solo permitir vender obra propia del bot) | Corto plazo (**Fase 3B**) |
| **Paper Chase / Code Cracker (`0xca418206`)** | **Alta** | **Bajo** | Muy bajo (solo texto `"1"/"2"/"3"`, sin animaciones complejas) | Corto plazo (**Fase 3C**) |
| **Pizzería (`0xea47ae39`)** | **Alta** | **Bajo–Medio** | Bajo–Medio (requiere 3 bots + validar `RingPhone` en `Players[1]`) | Corto plazo (**Fase 3C**) |
| **Laberinto 2P (`0x4A245A22`)** | **Alta** | **Medio** | Bajo (corregir bug `Reset()` en `OnConnection` + guía por chat) | Medio plazo (**Fase 3D**) |
| **Banda / Jam Session (`0x8ADFC7A2`)** | **Alta** | **Medio** | Medio (forzar `1x` por `System.Timers.Timer` en reloj real) | Medio plazo (**Fase 3D**) |
| **Club Nocturno — Pareja DJ ↔ Dancer** | **Alta** | **Medio** | Medio (adaptar `LotNpcManager` a `JobLot` + `OnlineJobID`/`StatusFlags` + evitar conflicto con `oj-nc-npc-standins`) | Medio plazo (**Fase 3D**) |
| **Fábrica de Robots (`job_type = 1`)** | **Media** | **Medio–Alto** | **Alto** (sin EOD; activar puestos es viable vía `GetPieMenu`, pero saber *qué herramienta* usar tras *Diagnose* depende de atributos `.iff` opacos) | Opcional futuro (**3E**) |
| **Restaurante Camarero (`job_type = 2`)** | **Media** | **Alto** | **Alto** (sin EOD; entregas cruzadas de platos con penalización `-50..-90` y ya funciona solo con chefs/ayudante NPC nativos) | Bajo ROI (no prioritario) |
| **Restaurante Cocinero (`job_type = 3`)** | **Baja** | **Alto** | Desactivado en FreeSO upstream (`VMOnlineJobsCall.cs:38, 49`) | No abordar |

---

## E) Plan de implementación en 4 micro-hitos (Fase 3A–3D)

### Fase 3A — Reloj offline unificado + Balanceo de Amistades y Habilidades *(Primer hito recomendado)*
- **Alcance:**
  1. `SoloOfflineClock` + persistencia `{ArchiveDataDirectory}/solo_clock.json` + integración en `LotContainer.ResyncTime()`, `UIUCP`, `CoreGameScreen`, `EmbeddedServer.Shutdown()` + fix del linger de 20 s al quedar `ClientCount == 0`.
  2. Nuevas opciones en `SoloOfflineConfig` (`EnableUnifiedClock`, `RelationshipGainMultiplier`, `SkillSpeedMultiplier`, `RemoveSoloSkillPenalty`).
  3. Overlay en memoria `BuildEffectiveTuning()` + replicación en caliente vía `VMNetTuningCmd` + ajuste de `VMRelationship.Execute` (solo ganancias positivas STR/LTR entre avatares).
  4. Controles correspondientes en `UISoloOfflineOptionsDialog` (botones cíclicos `1x / 2x / 3x` + toggles) y aviso claro respecto a `events.json`.
- **Por qué empezar por aquí:** impacto inmediato en cada minuto de juego, cero riesgo de pathfinding/EOD/animaciones y verificación rápida en <5 minutos (salir/entrar al mapa a `3x` y en pausa, reiniciar el juego, subir amistad y habilidad viendo el cambio instantáneo).

### Fase 3B — `"Pedir comida (Group Meal)"` + Acompañamiento en objetos de grupo
- **Alcance:**
  1. `CustomAction` en `VMPieMenuInteraction` / `UIPieMenuItem` + inyección en `UILotControl.Click` para residentes reales en casas ajenas.
  2. `VMNetAskResidentFoodCmd` (`VMCommandType = 53`) + `VMEventType.SoloOfflineAskFood` + `LotNpcManager.HandleAskForFood` con las 4 respuestas vía burbuja `VMNetChatCmd`.
  3. Sesgo de *activity mirroring* en `NpcAutonomyBrain` para caballetes/objetos de habilidad y dinero + permitir que los bots vendan/limpien su propia obra terminada para liberar estaciones.

### Fase 3C — Base cooperativa EOD (`CoopJobCoordinator`) + Paper Chase y Pizzería
- **Alcance:**
  1. Infraestructura común en `LotNpcManager` / `NpcAutonomyBrain`: asignación de bots a sesiones EOD, invocación temporal si faltan bots (p. ej. 3 compañeros en casa residencial), exención de auto-desconexión EOD / stuck watchdog y liberación limpia al salir el humano.
  2. Bot AI para **Code Cracker / Paper Chase** (solver Mastermind en `VMEODPaperChasePlugin`).
  3. Bot AI para **Pizzería** (selección inteligente de ingredientes en `VMEODPizzaMakerPlugin`).

### Fase 3D — Laberinto 2P, Banda (Jam Session) y Pareja en Club Nocturno
- **Alcance:**
  1. **Laberinto 2P:** corrección del bug `Reset()` en `OnConnection` + bot Logic guía por chat / bot Charisma.
  2. **Banda:** 3 bots músicos + copia de voto RockOn/SellOut + bloqueo temporal a `1x` durante la sesión para evitar desincronización de `SequenceTimer`.
  3. **Club Nocturno:** soporte de `LotNpcManager` en `JobLot` (`ShardId` real, `OnlineJobID`/`OnlineJobStatusFlags`) para bot pareja en el mismo `GroupID` (`DJ ↔ Dancer`).
  4. *(Opcional futuro — Fase 3E):* bot ayudante de activación de puestos en Fábrica de Robots y revisión del tope `NpcCatalogSize` (`15–16`) para alcanzar Grado 10 con amigos reales.
