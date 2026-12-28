# Diseño Técnico — Fase 5: Trabajos nativos restantes (Fábrica de Robots y Restaurante)

> **Auditoría y diseño (sin cambios en `.cs`, `.csproj` ni binarios)**
> - **Proyecto editable:** `C:\Proyectos\TSO-Offline\FreeSO`, rama `dev-offline`, sobre el commit `791c1ea3f`.
> - **Solo lectura:** `Simitone` y `Archivos-Juego`.
> - **Principio rector:** 100 % C#, reversible con `IsSoloOffline && EnableCoopBots`, y con los bots calculados como `plantilla objetivo - humanos` pensando ya en la Fase 6.

Las rutas de código son relativas a `TSOClient/`. Cada afirmación lleva una marca cuando importa la diferencia:

- **[VM]** ejecutado en una VM headless real con los XML y `.iff` del juego.
- **[BHAV]** leído en los árboles y tablas del `.iff` (con parches PIFF aplicados), sin ejecutarlo.
- **[Código]** leído en el C# del repositorio.
- **[Propuesta]** diseño todavía sin implementar ni probar.

---

## Resumen ejecutivo

1. **Hay un fallo real que arreglar antes que nada: el compañero del Club Nocturno (Fase 3C-2) no aparece en la partida real.** En producción todo `JobLot` es también `TransientLot`, y `CanOperateOnLot` sale con `false` antes de mirar si es un club. Los tests no lo ven porque pasan `isTransientLot: false`.
2. **Segundo fallo encadenado: un bot sin experiencia ni amigos solo dura una ronda.** Al cerrar la ronda el juego le baja de grado y le impide seguir en cualquier local de grado 1 o superior **[VM]**. Hoy los bots entran con `Experience = 0`.
3. **Fábrica de Robots: funciona, pero en solitario apenas se puede jugar.** Un jugador simulado completa entre 0 y 5 robots de unos 20 por ronda; en grados 5, 7 y 10 no completó ninguno, así que no cobra ni asciende. Con 2 bots sube a 10–19 **[VM]**. Es el trabajo que más gana con la fase.
4. **Camarero: ya funciona de principio a fin en solitario** (pedidos, cocina, propinas, experiencia y cierre) en todos los locales probados **[VM]**. No necesita arreglos; un bot de apoyo es una mejora opcional.
5. **Cocinero: dejarlo desactivado.** No es un cable suelto: el juego no tiene la parte jugable. Activarlo exigiría crear un minijuego propio, material de Fase 7.
6. **Sin bloqueo de velocidad.** Los tres trabajos cuentan el tiempo en ticks de VM y siguen siendo jugables a `2x` y `3x`.
7. **Dos sub-bloques:** **5A** (base común, reparación del Club y Fábrica) y **5B** (camarero de apoyo y tests de regresión del restaurante).

---

## 1. Base común de los `JobLot`

### 1.1 Cómo se entra a un trabajo

| Paso | Dónde | Detalle |
|---|---|---|
| Oferta de empleo | `tso.simantics/Primitives/VMOnlineJobsCall.cs` | `GetRandomJob` ofrece 3 de `{1, 2, 4, 5}`: robot, camarero, DJ y bailarín. Nunca `3` (cocinero) |
| Coche o taxi | `jobcontroller.iff` (`0x3161BB5B`) | El coche pasa en la hora previa al turno. `Call Cab For Work` vale desde esa hora hasta el final del turno y es gratis **[BHAV]** |
| Petición de solar | `FSO.Server/Servers/City/Handlers/JoinLotHandler.cs` | `LotId = 0x201 + (tipo - 1) * 0x10 + grado` |
| Emparejamiento | `FSO.Server/Servers/City/Domain/JobMatchmaker.cs` | Tipos `0` fábrica, `1` restaurante, `2` club. Máximo 4 humanos por oficio e instancia |
| Carga del local | `LotContainer.BlueprintReset()` | Lee `robotfactoryNN_00.xml`, `restaurantNN_00.xml` o `nightclubNN_00.xml`, y fija el grado del local en `Global[11]` |

**Horarios [BHAV]:** fábrica 09:00–17:00, restaurante 11:00–19:00, club 20:00–04:00. El controlador lee el reloj de la VM, que `ResyncTime()` ya alinea con `SoloOfflineClock`, así que taxi, coche y turno son coherentes entre sí.

**Duración:** una hora TSO son 5 minutos reales a `1x`, por lo que un turno dura 40 minutos reales y caben unas 3,6 rondas de 11 minutos (10 de trabajo y 1 de descanso).

### 1.2 Fichar: la regla que condiciona todo el diseño

`OnlineJobStatusFlags` guarda dos bits: `1` = trabajador válido y `2` = ha fichado. Los Sims entran con `1`.

- Se ficha **solo al cruzar la puerta del trabajo**, con oficio correcto, grado suficiente y **sin ronda en curso**.
- Con la ronda empezada la puerta rechaza al Sim hasta el siguiente descanso. Comprobado en fábrica y restaurante **[VM]**.
- Sin fichar no se puede usar ninguna estación, mesa ni herramienta.
- Salir por la puerta borra el fichaje; hacerlo a mitad de ronda aplica una penalización.

| Local | Cuándo empieza a contar el primer descanso (60 s) | Consecuencia |
|---|---|---|
| Fábrica | En cuanto hay **alguien** en el solar | Quien se entretiene fuera más de 60 s de juego pierde una ronda entera |
| Restaurante | Cuando hay **alguien fichado** | Nadie se queda fuera al llegar |
| Club | La pista no exige fichar | El compañero puede entrar en cualquier momento **[VM]** |

**Consecuencia:** los bots de fábrica y restaurante deben aparecer y fichar durante el descanso. Un `VMNetGotoCmd` a una casilla interior libre bastó para que cruzasen la puerta y fichasen en 1–10 s, a veces con un segundo intento **[VM]**.

### 1.3 Fallos encontrados en el soporte actual

| # | Fallo | Dónde | Efecto | Solución [Propuesta] |
|---|---|---|---|---|
| 1 | `if (_isTransientLot \|\| …) return false;` se evalúa antes que `_isJobLot` | `FSO.Server/Servers/Lot/Domain/LotNpcManager.cs:341`; `TransientLot` incluye los `JobLot` por `LotContainer.cs:463` | **El compañero del Club nunca aparece en la partida real** | Excluir los `JobLot` de esa condición |
| 2 | Los bots entran con `Experience = 0` y sin amigos garantizados | `LotNpcManager.BeginSpawnTemporaryCoopBot` | Tras la primera ronda bajan de grado y quedan fuera | Perfil de turno (1.4) |
| 3 | `DespawnAllForShutdown` está dentro de `if (!TransientLot)` | `LotContainer.Shutdown()`, líneas 2895–2909 | En un `JobLot` real no se ejecuta nunca. Hoy no deja rastro porque el local no se guarda, pero incumple la limpieza explícita | Llamarlo siempre, antes de ese bloque |
| 4 | `humanClientCount != 1` y tope de 1 bot (`_activeNpcs.Count >= 1`) | `CanOperateOnLot`, `BeginSpawnTemporaryCoopBot` | Impide plantillas de 2–3 bots y ata el diseño a un solo humano | Política de plantilla (1.5) |

**Pruebas del fallo 1.** El registro de `FSO.Windows/bin/Release/net9.0-windows/log/` recoge dos visitas al club (solar `545`, `0x221`), los días 26 y 27 de diciembre de 2026, sin ninguna línea `Temporary coop bot`. Pizza, Code Cracker, Laberinto y Banda sí la escriben. Los tests de `HeadlessVmIntegrationTests.cs` y `AuditRegressionTests.cs` construyen el gestor con `isTransientLot: false`, `ShardId = 1` e `Id = 0x221`; en producción son `true`, `0` y un `Id` con el bit `0x40000000`.

**Pruebas del fallo 2.** En un restaurante de grado 3, dos trabajadores con experiencia 0 y sin amigos acabaron la ronda 1 con grado 0, y al empezar la ronda 2 perdieron el fichaje. En la fábrica de grado 3 les pasó a los tres. Con los requisitos cubiertos, 3 de 3 siguieron fichados en los grados 3, 5, 8 y 10 **[VM]**. En el club el mismo árbol de ascenso se lanza tras cada pago, y su pista exige grado suficiente; ahí el efecto está **leído, no ejecutado [BHAV]**.

### 1.4 Perfil de turno del bot [Propuesta]

Requisitos nativos para conservar el grado `g` **[BHAV]**: habilidad principal `>= 100·g`, experiencia `>= 10·g²` y amigos `>= {1, 2, 3, 4, 5, 7, 9, 11, 13, 15}` para los grados 1 a 10.

El bot recibe estos valores **solo en el estado replicado con el que entra** (`VMNetSimJoinCmd`):

| Campo | Valor | Motivo |
|---|---|---|
| `OnlineJobInfo[oficio].Level` | Grado del local (`Global[11]`); en el club se mantiene el del humano | Es lo que comprueban la puerta y la verificación previa a cada ronda |
| `Experience` | `10·g² + 10` | Conserva el grado |
| Habilidad principal | `max(real, 100·g + 60)` | El margen absorbe la pérdida natural: hasta 11 puntos en dos rondas de grado 8 **[VM]** |
| Amigos | Relaciones con otros vecinos del catálogo hasta sumar **exactamente** los exigidos | Conserva el grado y a la vez impide que ascienda y muestre diálogos |
| Motivos | 80 en los básicos | Con los de llegada actuales, tras 3 rondas la vejiga baja a −47 y el humor a 2–5. El corte de las estaciones está en −90, así que aguantan, pero justos **[VM]** |

Nada de esto llega a SQLite: `SaveAvatars` ya omite a los `SoloOfflineNpc` en `JobLot`, y con ello también sus relaciones y habilidades.

**Efecto permitido y conocido:** la nómina de cada ronda pasa por `LotServerGlobalLink.PerformTransaction`, que sí suma dinero al vecino en SQLite. Solo puede subir su `budget`, igual que ya ocurre con otras actividades de pago, y respeta `budget >= 5000`.

### 1.5 Plantilla: cubrir huecos, no suponer un humano [Propuesta]

```text
humanos = Sims sin SoloOfflineNpc, vivos, con el oficio del local y grado suficiente
bots    = Clamp(objetivo(tipo, grado) - humanos, 0, tope(tipo) - humanos)
```

| Local | Objetivo total | Tope total | Con 1 / 2 / 3 / 4 humanos |
|---|---|---|---|
| Fábrica, grados 0–7 | 3 | 4 | 2 / 1 / 0 / 0 bots |
| Fábrica, grados 8–10 | 4 | 4 | 3 / 2 / 1 / 0 bots |
| Restaurante | 2 | 3 | 1 / 0 / 0 / 0 bots |
| Club | Parejas DJ–bailarín completas | Plazas de la pista | Un bot por cada humano sin pareja |

La función es pura y acepta cualquier número de humanos. El invariante actual (`ClientCount > 1` retira los bots) se conserva en **un único punto**, `AreJobBotsAllowed(humanClientCount)`. La Fase 6 solo tendría que cambiar esa línea.

Si entra otro humano, el bot sobrante termina su acción, suelta sus reservas y se va en el siguiente descanso. Con el invariante actual se va de inmediato.

---

## 2. Fábrica de Robots

### 2.1 Mecanismo real

No hay EOD ni plugin de C#: todo son objetos SimAntics.

| Pieza | Archivo / GUID | Función |
|---|---|---|
| Controlador | `oj-robotfactorycontroller.iff` `0x34040B89` | Rondas, robots, averías, nómina y ascensos |
| 8 estaciones | `oj-workstations.iff` `427CCF2D / 1A94CF80 / 2C144390` | Cada una añade una pieza al robot |
| Herramientas | `oj-toolstations.iff`, entre 3 y 12 según el grado | Dan la herramienta para reparar |
| Robots | `oj-robots.iff` `396C3CC2 / 97BDAA20 / B76CE813` | Avanzan solos por la cinta |

Los tres GUID son las series industrial, atómica y futurista.

**Bucle:** descanso de 60 s → verificación de trabajadores → ronda de 600 s → nómina y ascensos.

1. Sale un robot cada 30 s (grado 0) a 20 s (grado 10) y recorre la cinta, una casilla cada 16 ticks.
2. Al llegar a una estación **necesita que esté activada**. `Activate` dura unos 24 s y sirve **para un solo robot**. Si no lo está, el robot espera ahí y atasca a los de detrás.
3. Si la casilla siguiente está ocupada durante 10 s acumulados, **por otro robot o por una persona**, el robot explota y puede matar a quien esté al lado.
4. Cada ronda empieza con una estación averiada. Después, cada 120 s (grado 0) a 60 s (grado 10), cada estación tiene un 5 % de probabilidad de averiarse.

**Flujo de reparación:** `Diagnose` → `Get <herramienta>` → `Repair`, con 1, 2 o 3 herramientas según el grado.

- El diagnóstico es una tirada de Lógica y la reparación una de Mecánica; las dos pueden fallar y repetirse.
- **Cualquiera puede reparar** lo que otro diagnosticó.
- `Activate` y `Diagnose` hacen perder la herramienta que se lleva en la mano. Es el error más fácil de cometer.

**Atributos legibles desde C#.** El diseño de la Fase 3 los daba por opacos; no lo son:

| Objeto | Atributos |
|---|---|
| Estación | `0` segundos activada · `1`, `4`, `5` herramientas pendientes · `2` quién diagnosticó · `6` averiada · `7` en reparación |
| Robot | `0` casilla actual · `2` colisión · `5` activado · `6` espera proceso · `8` piezas completadas |
| Controlador | `0` robots completados · `4` estado (`0` parado, `1` descanso, `2` ronda) |
| Trabajador | `avatar.GetAttribute(8)` = herramienta en la mano (`0` ninguna) |

**Nómina:** cada trabajador fichado cobra **íntegro** `robots × (30 + 10·grado)` §, +2 de experiencia y una centésima de Mecánica o Lógica. No se reparte: **los bots no restan dinero al jugador**. Con 0 robots no hay ni dinero ni experiencia.

**Ascenso:** los requisitos de 1.4 para el grado siguiente. Como cada ronda da 2 de experiencia, una ronda sin robots es una ronda perdida.

### 2.2 Qué pasa hoy en solitario y cuántos bots hacen falta

Robots completados por ronda, media de 3 semillas. Jugador simulado con 1,5 s de reacción y bots con 1 s **[VM]**. "Máximo" es la cinta con todas las estaciones siempre activas.

| Grado | Máximo | Solo | 1 bot | 2 bots | 3 bots |
|---|---|---|---|---|---|
| 0 | 18 | 5,0 | 14,0 | **17,0** | 17,0 |
| 1 | 18 | 2,7 | 6,3 | **12,7** | 15,7 |
| 2 | 20 | 5,3 | 12,0 | **18,3** | 18,3 |
| 3 | 20 | 2,3 | 8,3 | **18,7** | 18,7 |
| 4 | 20 | 3,7 | 8,0 | **16,0** | 16,3 |
| 5 | 21 | 0,0 | 5,3 | **12,7** | 17,7 |
| 6 | 22 | 4,0 | 9,0 | **16,3** | 18,7 |
| 7 | 23 | 0,0 | 4,0 | **11,0** | 12,3 |
| 8 | 25 | 3,0 | 8,3 | 15,3 | **20,7** |
| 9 | 27 | 2,7 | 6,7 | 14,0 | **19,3** |
| 10 | 27 | 0,0 | 6,3 | 10,0 | **19,7** |

En negrita, la plantilla recomendada. Tres razones:

- **Hasta el grado 7 bastan 2 bots.** El tercero mejora poco o hace el trabajo él solo.
- **Protagonismo.** Con el jugador **sin hacer nada**, 2 bots completan 8,7 robots en el grado 0, 6,7 en el 3 y 6,0 en el 5; con él trabajando suben a 17,0, 18,7 y 12,7. Con 3 bots en el grado 5 harían 14,7 sin ayuda, y el jugador sobraría.
- **Grados 8–10.** Con 2 bots se queda en el 37–61 % del máximo; con 3, en el 71–83 %.

**Dinero por ronda** en el grado 0: 150 § solo y 510 § con 2 bots. En el grado 10: 0 § solo y unos 2.560 § con 3.

### 2.3 Velocidad

Todo cuenta en ticks, así que la pausa y la aceleración no rompen nada. Lo único que cambia es cuánto tiempo de juego tarda en reaccionar la persona. Los botones `2x` y `3x` multiplican por 3 y por 6, de modo que 1,5 s de reacción pasan a 4,5 s y 9 s de juego:

| Grado (plantilla) | `1x` | `2x` | `3x` |
|---|---|---|---|
| 0 (2 bots) | 17,0 | 17,3 | 17,3 |
| 5 (2 bots) | 12,7 | 11,0 | 11,3 |
| 10 (3 bots) | 19,7 | 13,0 | 16,0 |

**Decisión: no bloquear la velocidad.** `RequiresNormalSpeedLock` sigue siendo exclusivo de la Banda. En el grado 10 el resultado baja al acelerar, pero sigue muy por encima de los 0 robots en solitario.

Matiz: a `3x`, el descanso de 60 s dura 10 s reales. No afecta a la llegada, porque un local nuevo arranca a `1x`, ni entre rondas, porque el jugador ya está dentro.

### 2.4 Máquina de estados del bot [Propuesta]

```text
Aparecer ─► Fichar ─► Esperar ronda ─► Decidir ─► Caminar/Actuar ─► Pausa (30 ticks) ─┐
              │ reintento cada 90 ticks     ▲                                         │
              └─ ronda empezada: esperar    └─────────────────────────────────────────┘
Desde cualquier estado: Atascado (cancelar) · Muerto (sustituir) · Salir
```

**Al empezar la sesión** se calcula una vez el orden de la cinta: desde la casilla de inicio, seguir la casilla de cinta adyacente que no sea la anterior. Es la misma regla que usa `Helper - Get Next Tile` **[BHAV]**. Da el índice de cada estación y permite calcular cuándo llega cada robot.

**Decisión**, cuando el bot está libre. Es la política usada en las mediciones; gana la opción con más prioridad:

| Prioridad | Acción | Condición |
|---|---|---|
| 1 | `Repair` | Lleva una herramienta que necesita una estación ya diagnosticada |
| 2 | `Activate` en estación con robot esperando | El atasco es inmediato |
| 3 | `Get <herramienta>` | Hay una estación diagnosticada, no lleva herramienta útil y nadie más la está trayendo |
| 4 | `Activate` preventivo | El próximo robot llega en menos de 20 s, descontando lo que tarda en ir |
| 5 | `Diagnose` | Estación averiada sin diagnosticar |
| 6 | Esperar en una casilla libre **fuera de la cinta** | Nada que hacer |

- Si un robot está parado en la estación averiada, su diagnóstico y sus herramientas pasan al nivel de la prioridad 2.
- Si lleva una herramienta que hace falta, las opciones 2 y 4 se penalizan, porque activar la haría desaparecer.
- `VMNetInteractionCmd` enviado desde el servidor **no vuelve a comprobar la disponibilidad** **[Código]**. El bot comprueba en C# que la estación siga libre, averiada o diagnosticada justo antes de ordenar.
- La lógica es una función pura: recibe una foto de estaciones, robots y trabajadores y devuelve una decisión. Así se prueba sin VM.

**Convivencia con el jugador:**

1. Cada bot reserva su objetivo; ningún otro bot lo elige.
2. Una estación o herramienta a la que apunte la cola de un humano queda **excluida**. Si el bot iba hacia ella y aún no la usa, cancela.
3. **El diagnóstico y la reparación son del jugador primero.** El bot espera 8 s antes de atender una avería, salvo que haya un robot atascado en ella.
4. Un bot nunca se queda parado sobre la cinta ni cruza la puerta durante una ronda.

**Recuperación:**

- 450 ticks sin moverse o 1.200 en la misma acción: cancelar y volver a decidir. Se reutilizan `IsRouteStalled` e `IsRouteCoolingDown` de `CoopBotCoordinator`.
- Diálogos: `HandleReactiveState` ya los cierra. Es otra razón para no acercar bots a la puerta en plena ronda, porque esa respuesta automática podría aceptar la salida.
- Muerte por robot: se vio de forma ocasional. El bot se retira y se sustituye en el siguiente descanso, con un máximo de 2 sustituciones por turno.

**Aviso opcional:** si quedan 20 s de descanso y el jugador sigue sin fichar, un bot dice en burbuja *"¡Entra ya, que empieza el turno!"*. Evita perder una ronda de 10 minutos.

---

## 3. Restaurante: Camarero

### 3.1 Estado real

**Funciona de principio a fin y se puede jugar en solitario.** El juego pone 3 cocineros, 1 ayudante de sala y los clientes. Se simularon más de 150 rondas en los grados 0, 1, 2, 3, 4, 7 y 8, que cubren los 7 locales existentes **[VM]**.

| Fase | Resultado |
|---|---|
| Entrada y fichaje | Correcto; el descanso no corre hasta que alguien ficha |
| `Take Order` → `Add Ticket` → cocina → `Pickup Order` → `Deliver Food` → `Present Check` | Correcto en mesas, reservados y barra |
| Propinas | Cada camarero fichado cobra **el bote completo**, sin repartir |
| Experiencia y Carisma | +2 y una centésima por ronda, si hubo propinas |
| Cierre de ronda | Entre inmediato y 38 s; ninguna ronda quedó colgada esperando clientes |
| Ascenso y descenso | Correcto, con los requisitos de 1.4 |

**Lo que se buscó y no es un problema:**

- **`LotNpcManager`:** en un `JobLot` no genera visitantes ni residentes, y tampoco mantenimiento.
- **`SocialSupportPlanner`:** `CanReceiveSocialSupport` devuelve `false` en cualquier `JobLot`.
- **`2x` y `3x`:** los temporizadores son de ticks.
- **Taxi y horario:** usan el reloj de la VM, ya unificado.

**Diferencias menores, sin acción:**

- El emparejador admite 4 camareros y el restaurante está ajustado para 3. La plantilla de bots respeta 3.
- `oj-rest-patron.iff` no está en `JobTuningFilter`, así que un ajuste de clientes en `fso_tuning` no se aplicaría aquí.

**No comprobado:** el recorrido en el cliente gráfico (taxi, transición, interfaz del turno) y el guardado del ascenso en el servidor real. Van en la lista de prueba manual de 5B.

### 3.2 ¿Merece la pena un bot de apoyo?

Propinas medias por ronda y por camarero: jugador con 3 s de reacción, 2 semillas de 2 rondas **[VM]**.

| Grado | Solo | 1 bot | 2 bots | Jugador quieto, 1 bot | Jugador quieto, 2 bots |
|---|---|---|---|---|---|
| 0 | 319 | 503 | 515 | 373 | 516 |
| 2 | 261 | 668 | 815 | — | — |
| 3 | 816 | 1.211 | 2.602 | — | — |
| 4 | 792 | 1.646 | 2.362 | 949 | 1.691 |
| 7 | 668 | 2.363 | 3.364 | — | — |
| 8 | 1.327 | 2.407 | 3.554 | 1.354 | 2.437 |

- En solitario se cobra en todos los grados, a diferencia de la fábrica.
- **Un bot ya multiplica los ingresos por 1,5–3,5.** Con 2, un jugador parado gana en los grados 4 y 8 alrededor del doble que trabajando solo.
- Con reacción de 9 s (`3x`) y 1 bot siguen entrando 485, 1.499 y 1.943 § en los grados 0, 4 y 8.

**Decisión: un solo bot de apoyo, en 5B y con prioridad baja.** El camarero no depende de él. Si se prefiere no tocar el restaurante, 5B puede quedarse solo en los tests de regresión.

### 3.3 Reglas del camarero bot [Propuesta]

Prioridad: entregar plato en mano → recoger plato que alguien espera → colgar comanda → cobrar → tomar nota → retirar platos.

Reglas aprendidas en la VM; saltarse cualquiera produce bucles:

1. Detectar mesas por su semiglobal `oj-rest-tableglobals`, no por nombre de archivo: los reservados y la barra también son mesas.
2. Leer el estado en la pieza principal de la mesa (atributo `28 = 1`).
3. Entregar solo si el pedido de algún cliente (`atributo 1`) coincide con el tipo del plato (`atributo 16`). El menú ofrece la entrega aunque no coincida.
4. No recoger platos que nadie espera.
5. Cobrar solo cuando todos han comido y no queda plato sucio encima; si queda, `Bus Table` primero.
6. Reservar mesa y plato, y ceder siempre los que ya atienda un humano.

---

## 4. Restaurante: Cocinero

**Veredicto: dejarlo desactivado y tratarlo como contenido nuevo en Fase 7.** Está incompleto en todas las capas:

| Capa | Estado |
|---|---|
| Contratación | `GetRandomJob` nunca lo ofrece e `IsJobAvailable` devuelve `false` para el oficio `3` **[Código]** |
| Transporte | El controlador de coches solo contempla los oficios 1, 2, 4 y 5 **[BHAV]** |
| Emparejamiento | El oficio `3` acaba en el **club nocturno**: las líneas que lo unían al restaurante están comentadas en `JoinLotHandler.cs` **[Código]** |
| Puerta | `Is Worker Valid?` exige el oficio 2, así que rechaza al cocinero **[BHAV]** |
| Trabajo | `Get an Order` anima al Sim, muestra un diálogo y **borra la comanda** sin crear comida **[BHAV]** |
| Cocinar | Toda la cadena real es de los cocineros NPC, con interacciones ocultas de su propia tabla **[BHAV]** |
| Pago y ascenso | Sin rama para el cocinero en las tablas de pago; los títulos son provisionales (`Cook grade 0`…) **[BHAV]** |
| Convivencia | Siempre aparecen 3 cocineros NPC que harían el mismo trabajo **[BHAV]** |

Descomentar el emparejador y ofrecer el empleo solo lograría que el jugador llegase a un local que no le deja entrar. Y si entrase, perdería los pedidos.

Un cocinero jugable necesitaría una actividad propia en C# (comandos, interfaz, pago y ascenso) y retirar a un cocinero NPC sin tocar los `.iff`. En 5B solo se añade un test que garantiza que **sigue sin ofrecerse**.

---

## 5. Integración en el código [Propuesta]

### 5.1 Piezas

`CoopBotCoordinator` se basa en plugins EOD, y ni la fábrica ni el restaurante tienen uno. Ampliarlo mezclaría dos modelos distintos en un archivo de 1.736 líneas, así que se crea un coordinador hermano y el club se queda donde está.

| Archivo | Cambio | Bloque |
|---|---|---|
| `FSO.Server/Servers/Lot/Domain/JobLotPolicy.cs` **(nuevo)** | Funciones puras: `JobLotKind` a partir de `{job:0\|1\|2:`, plantilla, topes, perfil de turno y ventana de aparición | 5A |
| `…/RobotFactoryBotPlanner.cs` **(nuevo)** | Función pura de decisión y trazado de la cinta | 5A |
| `…/JobLotBotCoordinator.cs` **(nuevo)** | Fichaje, reservas, órdenes, vigilancia de atascos, sustituciones y `EndSession` | 5A |
| `…/LotNpcManager.cs` | `CanOperateOnLot`; `TickNightclubJobLot` pasa a `TickJobLot` con reparto por tipo; perfil de turno; tope por plantilla; limpieza | 5A |
| `…/LotContainer.cs` | `DespawnAllForShutdown` fuera de `if (!TransientLot)` | 5A |
| `tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` | Solo el texto de ayuda de `EnableCoopBots` | 5A y 5B |
| `…/RestaurantBotPlanner.cs` **(nuevo)** | Función pura de decisión del camarero | 5B |

**Configuración:** se reutiliza `EnableCoopBots`. `SoloOfflineConfig` no cambia.

### 5.2 Ciclo de vida

1. `CanOperateOnLot` acepta un `JobLot` conocido si hay `SoloOffline`, `EnableCoopBots`, permiso por número de humanos y no es modo espectador.
2. `TickJobLot` calcula la plantilla. En fábrica y restaurante pide bots solo si el turno está abierto y el controlador está en descanso o a menos de 30 s de él.
3. Cada bot entra con su perfil, ficha y trabaja. Entre rondas se queda dentro.
4. Fuera de horario no se piden sustitutos y los bots se retiran.
5. **Salida:** al apagar la opción, irse el humano o cerrar el local, se cancelan acciones, se borran reservas y se desconecta a cada bot.

### 5.3 Invariantes que se conservan

| Invariante | Cómo |
|---|---|
| Los datos laborales de los bots no se guardan en SQLite | `SaveAvatars` ya filtra; el perfil solo vive en el estado de entrada. Única excepción: el dinero de la nómina (1.4) |
| `budget >= 5000` | Se mantiene la recarga previa a la entrada |
| `RandomSeed` y `TempRegisters` intactos | Los planificadores leen atributos y no llaman a `CheckAction` ni `GetPieMenu`. Si hiciera falta, copia y restauración en `try/finally` |
| Azar propio | `System.Random` privado para desempates y pausas |
| Bots fuera de `ClientCount` | Entran con `ForwardCommand` y la marca `SoloOfflineNpc` |
| Un fallo de bots no cierra el local | Se ejecutan dentro de `TryRunNpcManager` |
| Reversible | Con `EnableCoopBots` apagado, el `JobLot` se comporta como el original |

---

## 6. Plan de implementación

### 5A — Base común, Club reparado y Fábrica

Primero lo que ya está roto y tiene menos riesgo:

1. Corregir `CanOperateOnLot` y `Shutdown()`, y pasar los tests del club a un contexto igual al de producción.
2. `JobLotPolicy` y perfil de turno, aplicados también al compañero del club.
3. `RobotFactoryBotPlanner` con sus tests unitarios.
4. `JobLotBotCoordinator` y conexión en `LotNpcManager`.
5. Tests headless de la fábrica, texto de ayuda y `CLAUDE.md`.

El paso 1 no debería publicarse sin el 2: el club recuperaría a su compañero, pero en los locales de grado 3 y 7 previsiblemente lo perdería tras la primera ronda.

### 5B — Camarero

1. Tests de regresión del restaurante sin bots.
2. Test que confirma que el cocinero sigue desactivado.
3. `RestaurantBotPlanner` y un bot de apoyo (opcional).
4. Prueba manual en el cliente: taxi, turno completo, ascenso guardado y salida.

### 6.1 Tests

**Ayuda común en `HeadlessVmFixture`:** cargar un XML real de `JobLot` copiado a `%TEMP%`, con contexto de producción: `isTransientLot: true`, `ShardId = 0` e `Id` con `0x40000000`. Debe enviar siempre un `VMNetTuningCmd`: sin tuning, el pago lanza una excepción que reinicia al Sim y falsea el resultado.

| Archivo | Nivel | Qué comprueba |
|---|---|---|
| `JobLotPolicyTests.cs` **(nuevo)** | Unit | Tipo según nombre; plantilla con 0–5 humanos por tipo y grado; nunca supera el tope; perfil que conserva el grado y no asciende en los grados 0–10 |
| `RobotFactoryBotPlannerTests.cs` **(nuevo)** | Unit | Prioridades; no activa con una herramienta necesaria en la mano; no duplica objetivos; cede ante el humano; nunca espera sobre la cinta |
| `RestaurantBotPlannerTests.cs` **(nuevo, 5B)** | Unit | Plato y pedido coincidentes; retirar antes de cobrar; reservas |
| `JobLotHeadlessTests.cs` **(nuevo)** | Headless | Los casos de abajo |

**Casos headless de 5A:**

- Club con contexto de producción: aparece el compañero. **Debe fallar con el código actual.**
- Club de grado 3: el compañero conserva grado y puesto tras un pago.
- Fábrica de grados 0, 5 y 10: los bots fichan en el descanso, completan más robots que el jugador solo y siguen fichados en la ronda 2.
- Bot que llega con la ronda empezada: espera y ficha en el siguiente descanso.
- Dos humanos en la política de plantilla: un bot menos.
- Apagar `EnableCoopBots` y cerrar el local: 0 bots, 0 llamadas a guardar y datos laborales de SQLite sin cambios.

**Casos headless de 5B:** ronda completa con propinas, experiencia y cierre en los tres estilos de local; con bot, ningún plato entregado a quien no lo pidió; `GetRandomJob` nunca devuelve `3`.

Una ronda son unos 20.000 ticks, así que cada grado irá en un test aparte. Las comparaciones usarán márgenes amplios y varias semillas, porque hay azar en averías, pedidos y tiradas.

---

## 7. Límites de esta auditoría

- **El jugador de las mediciones es simulado:** elige bien y reacciona en un tiempo fijo. Una persona rendirá distinto; las tablas sirven para comparar plantillas, no para prometer resultados.
- **La cesión al jugador no estaba en la simulación:** los bots medidos evitaban duplicar objetivos, pero no esperaban 8 s ante una avería. El resultado real puede ser algo menor.
- **Pocas semillas:** 3 en la tabla de la fábrica y 2 en la del restaurante.
- **Ajustes nativos:** no se encontró ninguna `fsoarchive.db` en la búsqueda rápida, así que no se descarta que la partida tenga valores `oj-*` propios en `fso_tuning`.
- **Sin cliente gráfico:** todo se midió en VM headless.
- **Requisitos cubiertos:** los trabajadores simulados de las tablas del restaurante cumplían los de su grado. Un jugador que no los cumpla bajará de grado al acabar la ronda; es el comportamiento original.
- **No se ejecutaron** los tests ni las compilaciones del repositorio, porque no hay cambios de código.
