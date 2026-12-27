# Diseño Técnico — Fase 4: Solares más vivos, catálogo de vecinos, apoyo social y fluidez de IA

> **Auditoría y diseño (sin cambios en `.cs`, `.csproj` ni binarios)**
> - **Proyecto editable:** `C:\Proyectos\TSO-Offline\FreeSO`, rama `dev-offline`, sobre el commit `785f5bc75`.
> - **Solo lectura:** `Simitone` y `Archivos-Juego`.
> - **Principio rector:** 100 % C#, reversible con `IsSoloOffline` + `SoloOfflineConfig`, y con la ocupación calculada como `objetivo - humanos` pensando ya en la Fase 6.

Las rutas de código son relativas a `TSOClient/`. Cada afirmación lleva una de estas marcas cuando importa la diferencia:

- **[VM]** ejecutado en una VM headless real con los assets del juego.
- **[BHAV]** leído en los árboles y tablas del `.iff` (con parches PIFF aplicados).
- **[Código]** leído en el C# del repositorio.
- **[Propuesta]** valor o mecanismo de diseño, todavía sin implementar ni probar.

---

## Resumen ejecutivo

1. **Sociales no intrusivas: las hay, y suben hasta +15 de `Social`.** `Applaud` y `Serenade` dieron +15 al jugador sin tocar su acción, su cola ni su posición en 6 situaciones **[VM]**. `Cheer Up` interrumpe y queda descartada; `Admire` no existe entre Sims.
2. **Hoy ningún vecino del catálogo puede dar serenatas.** `Serenade` exige Creatividad 8,00 (`800`) y el máximo actual es `400`. El catálogo nuevo incluye 4 músicos.
3. **Catálogo: de 8 a 28 vecinos**, con caras y ropa fijas. El sorteo actual puede asignar cabezas de oso, payaso o robot y trajes de superhéroe, porque están en las mismas colecciones.
4. **Densidad: `Normal / Animado / Lleno`**, con un máximo de **14 NPCs**. La CPU del servidor no es el límite: con 14 NPCs muy activos, un frame a `3x` usa de media unos 3 ms de 33 ms **[VM]**.
5. **El defecto de fluidez más visible es que los vecinos se quedan enganchados.** Con 4–14 NPCs hubo entre 0 y 3 decisiones nuevas en 72 minutos TSO **[VM]** (con un matiz importante, ver 4.1).
6. **Dos sub-bloques:** **4A** población (catálogo, densidad, llegadas y rotación) y **4B** vida social (apoyo no intrusivo, variedad y anticongestión).

---

## 1. Catálogo de vecinos

### 1.1 Estado actual

| Hallazgo | Dónde |
|---|---|
| 8 presets fijos; a partir del noveno, vecinos genéricos con descripción idéntica | `FSO.Server/Utils/SoloNpcSeeder.cs` (`BasePresets`, `BuildPreset`) |
| `NpcCatalogSize` se recorta a `0..16` en **dos** sitios | `EnsureSeeded` y `EnsureSeededWithOutfitPools` |
| `NpcCatalogSize = 8` ya suele estar guardado en `archiveConfig.json` | Cambiar solo el valor por defecto **no tendría efecto** en partidas existentes |
| Cabeza y cuerpo al azar en `ea_*_heads.col` / `ea_*.col` | Incluye disfraces y máscaras |
| Un único pijama y un único bañador por género | Constantes `MALE_SWIMWEAR`, etc. |
| Habilidades entre 100 y 400 | Nadie alcanza el 800 de `Serenade` |

### 1.2 Apariencias verificadas en `Archivos-Juego`

| Colección | Entradas | Con los 3 tonos de piel válidos |
|---|---:|---:|
| `ea_female_heads.col` | 235 | 235 |
| `ea_female.col` | 226 | 226 |
| `ea_male_heads.col` | 189 | 189 |
| `ea_male.col` | 172 | 172 |
| Pijamas (`purchasable.xml`) F / M | 42 / 45 | 42 / 45 |
| Bañadores (`purchasable.xml`) F / M | 31 / 17 | 31 / 17 |

La validez técnica no basta: al ver las miniaturas aparecen vacas, osos polares, gorilas, payasos, calaveras, robots y superhéroes. Por eso el catálogo usa **IDs elegidos a mano**.

### 1.3 Catálogo propuesto: 28 vecinos (14 mujeres y 14 hombres)

Los 8 actuales conservan ID, apariencia, habilidades y relaciones. Se añaden 20. Habilidades en unidades internas (`100` = 1 punto), en el orden **Cocina / Carisma / Creatividad / Lógica / Mecánica / Cuerpo**.

| # | Nombre | Piel | Cabeza | Cuerpo | Habilidades | Personalidad |
|--:|---|:-:|---|---|---|---|
| 9 | Carmen Ibarra | 0 | `0x1B20000000D` | `0x340000000D` | 700/300/200/150/100/100 | Cocinera veterana |
| 10 | **Lucia Herrera** ♪ | 1 | `0x18F0000000D` | `0x270000000D` | 150/350/**850**/150/100/150 | Guitarrista |
| 11 | Ines Duarte | 0 | `0x1E80000000D` | `0x300000000D` | 150/150/250/650/250/100 | Investigadora reservada |
| 12 | Amara Okoye | 2 | `0x2200000000D` | `0x4AE0000000D` | 150/400/300/100/100/600 | Bailarina |
| 13 | Nuria Campos | 1 | `0x4830000000D` | `0xE0000000D` | 100/200/150/300/550/200 | Restauradora de muebles |
| 14 | **Renata Fuentes** ♪ | 1 | `0x2180000000D` | `0x4B20000000D` | 100/450/**820**/100/100/200 | Cantante |
| 15 | Teresa Aguilar | 0 | `0x4C60000000D` | `0x4A50000000D` | 400/600/200/250/100/100 | Abuela del barrio |
| 16 | Mei Tanaka | 0 | `0x4CE0000000D` | `0xC20000000D` | 200/250/350/500/200/150 | Diseñadora de juegos |
| 17 | Olivia Prado | 1 | `0x2350000000D` | `0x70000000D` | 450/200/150/150/350/300 | Jardinera |
| 18 | Paula Rios | 2 | `0x2090000000D` | `0x4BB0000000D` | 200/300/100/150/150/550 | Entrenadora |
| 19 | Tomas Herrero | 0 | `0x3CE0000000D` | `0x4F60000000D` | 200/300/150/700/200/100 | Profesor jubilado |
| 20 | Ramiro Salas | 1 | `0x3BA0000000D` | `0x2590000000D` | 150/650/200/250/100/150 | Comerciante hablador |
| 21 | **Kofi Mensah** ♪ | 2 | `0x3D60000000D` | `0x28C0000000D` | 200/400/**880**/150/100/150 | Músico de jazz |
| 22 | Bruno Leal | 1 | `0x4620000000D` | `0x4E50000000D` | 100/150/200/250/600/250 | Manitas |
| 23 | Oscar Nielsen | 0 | `0x3A90000000D` | `0x4EC0000000D` | 650/250/150/100/250/200 | Parrillero |
| 24 | Ernesto Vidal | 1 | `0x3E10000000D` | `0x2830000000D` | 250/500/150/400/100/100 | Anfitrión tranquilo |
| 25 | Samir Haddad | 2 | `0x3F50000000D` | `0x2600000000D` | 500/450/200/200/150/150 | Hostelero |
| 26 | **Leo Marquez** ♪ | 0 | `0x4080000000D` | `0x2560000000D` | 100/300/**840**/100/250/200 | Rockero |
| 27 | Gael Torres | 1 | `0x3EE0000000D` | `0x4E10000000D` | 100/150/100/300/700/250 | Mecánico |
| 28 | Adrian Costa | 2 | `0x4FD0000000D` | `0x4F30000000D` | 200/300/100/100/150/700 | Deportista |

- Presupuestos entre `26000` y `50000`, igual que los actuales.
- 28 cubre los 15 amigos que indicas para el Grado 10 y deja reserva: 14 presentes + 3 bots cooperativos = 17, quedan 11 para rotar.
- Pijamas y bañadores rotan entre IDs verificados. Pijama F: `0x5150000000D`, `0x2E0000000D`, `0x5190000000D`, `0x51D0000000D`, `0xB70000000D`, `0x5260000000D`. Pijama M: `0x5440000000D`, `0x54D0000000D`, `0x5510000000D`, `0x5560000000D`, `0x5590000000D`, `0x55E0000000D`. Bañador F: `0x620000000D`, `0x1550000000D`, `0x15A0000000D`, `0x5350000000D`. Bañador M: `0x5470000000D`, `0x2FE0000000D`, `0x3710000000D`, `0x3760000000D`.
- Pendiente: las cabezas y los cuerpos se eligieron por miniatura. Conviene un repaso visual dentro del juego al cerrar 4A.

### 1.4 Migración idempotente sobre `fsoarchive.db`

1. **Suelo de catálogo.** Una sola función `ResolveCatalogTarget(cfg)`: `0` sigue significando "desactivado"; cualquier otro valor da `Clamp(Max(28, cfg), 28, 40)`. Así, el `8` ya guardado no bloquea la ampliación.
2. **Buscar por nombre, no por posición.** Con `SeedLock` tomado: leer los avatares de `__solo_npc_neighbors`, calcular qué presets faltan con `HasPresetNameOrVariant` y crear solo esos, hasta `objetivo - existentes`. Ese tope evita crear de más si se renombró un vecino.
3. **No escribir en los 8 existentes.** Sin `UPDATE` ni `DELETE` sobre ellos, su `avatar_id` no cambia y las relaciones quedan intactas.
4. **Trigger `budget < 0`.** Se dispara con `UPDATE`. Los nuevos nacen con `budget >= 26000`, y el `UpdateAvatarLotSave` posterior a `Create` no introduce presupuestos negativos.
5. **Cortes a mitad.** Cada vecino se crea por separado y el siguiente arranque completa los que falten. Si uno quedó creado sin motivos ni habilidades (todo a cero), se repite solo su `UpdateAvatarLotSave`.
6. **Choque con un Sim del jugador.** `ResolveUniqueName` ya genera "Nombre II".
7. **Vuelta atrás.** Una versión anterior ignora los vecinos sobrantes.

Recomendación: copiar a mano `fsoarchive.db` antes del primer arranque con la Fase 4A.

---

## 2. Densidad dinámica y límites reales

### 2.1 Límites del motor

| Límite | Valor real | ¿Afecta a los NPCs? |
|---|---|---|
| Aforo del solar (`LotHost.cs`, `_Visitors.Count >= (HighMax ? 256 : 24)`) | 24; 256 con `admit_mode > 4` o categoría `community` | **No.** Cuenta sesiones humanas |
| Tope de avatares en la VM | No encontré ninguno en `VM`, `VMContext`, `VMEntity` ni `VMNetSimJoinCmd` | No |
| Tope actual de NPCs (`LotNpcManager.GetMaxNpcs`, L332) | `0..8`; en la práctica 2 residencial y 4 comunitario | **Sí, es el límite efectivo** |
| Bots cooperativos temporales | 3, fuera del cupo | Se suman al total |

Probé hasta 20 NPCs sin excepciones. El máximo de **14** es una decisión de jugabilidad y margen, no un límite técnico.

### 2.2 Coste de CPU medido

**Método [VM]:** lote 503 (unas 1.350 entidades), i7-1260P, compilación Release, 1.800 ticks de calentamiento descartados y 7.200–10.800 ticks medidos. "Exigente" obliga a cada NPC a cambiar de actividad cada 1.500 ticks. Un frame a `3x` son 6 ticks y dispone de 33,3 ms. Una sola pasada por configuración.

| Escenario | `vm.Tick` media | `LotNpcManager.Tick` media | Decisión p50 / p95 / máx. | Frames > 33 ms |
|---|---:|---:|---:|---:|
| 0 NPCs | 0,20 ms | 0,009 ms | — | 1 de 1.800 |
| 8, tranquilo | 0,13 ms | 0,007 ms | sin decisiones | 1 de 1.800 |
| 14, tranquilo | 0,13 ms | 0,011 ms | 2,7 / 2,8 / 2,8 ms | 0 de 1.800 |
| 20, tranquilo | 0,28 ms | 0,022 ms | 3,1 / 4,1 / 4,1 ms | 3 de 1.800 |
| 8, exigente | 0,38 ms | 0,043 ms | 4,1 / 6,3 / 20,7 ms | 0 de 1.200 |
| **14, exigente** | **0,45 ms** | **0,056 ms** | **3,7 / 6,4 / 16,0 ms** | **5 de 1.200** |

- Con 14 NPCs exigentes: `(0,45 + 0,056) × 6 ≈ 3 ms` por frame, cerca del 9 % del presupuesto.
- En los casos tranquilos la diferencia entre 0 y 14 NPCs queda dentro del ruido.
- Cada decisión cuesta unos 4 ms, así que **debe mantenerse un máximo de una decisión por tick**.
- Durante el calentamiento hubo decisiones de 35–129 ms, atribuibles a la primera ejecución y a cachés vacías. Es un tirón puntual al entrar.
- **No medido:** la VM del cliente, que repite la simulación en el mismo proceso, el dibujado de 14 avatares ni la red. Hay que comprobarlo jugando antes de dar "Lleno" por bueno.

### 2.3 Fórmula de ocupación

```csharp
// Función pura, sin acceso a VM ni a configuración global.
static int ComputeNpcSlots(int targetOccupancy, int humanCount) =>
    humanCount <= 0 ? 0 : Math.Clamp(targetOccupancy - humanCount, 0, 14);
```

`targetOccupancy` cuenta **todos los Sims**: humanos, residentes reales y visitantes. Los residentes ocupan huecos antes que los visitantes.

| Tipo de solar | Normal | Animado | Lleno |
|---|---:|---:|---:|
| Residencial | 3 (2 NPCs) | 5 (4 NPCs) | 7 (6 NPCs) |
| Money / Skills | 5 (4) | 8 (7) | 12 (11) |
| Entertainment / Welcome / Games / Community | 5 (4) | 10 (9) | 15 (14) |
| Romance / Services / Shopping / Offbeat | 5 (4) | 8 (7) | 11 (10) |

Entre paréntesis, NPCs con un humano. `Normal` reproduce exactamente los topes de hoy.

Ajustes sobre el objetivo **[Propuesta]**:
- **Madrugada comunitaria (2–6 h):** la mitad de los huecos, redondeando hacia arriba. Con `Normal` da 2, como ahora.
- **Horas tranquilas residenciales:** sin cambios (sin llegadas de 22 a 8 h; las visitas se van de 23 a 7 h).
- **Capacidad del solar:** `min(huecos, max(huecos en Normal, objetos utilizables / 2))`. Evita 14 Sims de pie en un solar casi vacío.
- **Residentes:** con `Animado` o `Lleno` se reserva al menos 1 hueco para visitantes. Además, `_residentPoolExhausted` debe marcarse también al alcanzar el cupo de residentes; hoy solo se marca al agotar los candidatos, y eso puede bloquear las visitas.
- **Solares de trabajo:** sin cambios. Solo el Nightclub admite su bot compañero.

### 2.4 Relación con la Fase 6

La fórmula ya acepta N humanos. **La Fase 4 no cambia la invariante actual:** `CanOperateOnLot` (L297) exige un único humano y `OnHumanCountChanged` (L1745) despide a los NPCs si llega otro. La Fase 6 deberá:

1. Sustituir esas dos condiciones por una política única (`NpcPresencePolicy`).
2. Retirar el excedente de uno en uno, visitantes antes que residentes, en vez de vaciar el solar.
3. Dejar de seguir solo al primer humano (`UpdateHumanIdleState`, L815, y `UpdateHumanTracking`).

En la Fase 4, el código nuevo recibirá la lista de humanos para no aumentar esa deuda.

### 2.5 Configuración

- `NpcDensity` (`npcDensity`): enumeración `Normal = 0`, `Animado = 1`, `Lleno = 2`. Campo `volatile`, valores fuera de rango recortados e incluido en `Clone()`.
- **Valor por defecto recomendado: `Animado`.** Al ser una clave nueva, también se aplica a las partidas existentes.
- `MaxNpcsOnResidentialLot` y `MaxNpcsOnCommunityLot` se conservan por compatibilidad: solo actúan como tope manual si difieren de sus valores históricos (`2` y `4`).
- Al subir la densidad en caliente empiezan a llegar vecinos. Al bajarla, el excedente se marcha de uno en uno.

### 2.6 Llegadas escalonadas y rotación

Hoy el primer visitante llega a los 450 ticks y los demás cada 1.350. Llenar 14 huecos llevaría unos 10 minutos a `1x`, y con visitas de 240 min TSO ±15 % muchos se irían casi a la vez.

| Mecanismo | Propuesta |
|---|---|
| Primera mitad del objetivo | Una llegada cada 150–300 ticks |
| Segunda mitad | Una cada 450–900 ticks |
| Llenado de 14 huecos | Unos 6.300 ticks: 3,5 min a `1x`, 35 s a `3x` |
| Separación real mínima | 1 s entre consultas a SQLite |
| Duración de la visita | 144–336 min TSO (±40 %) |
| Salidas | Como mucho una cada 600 ticks, salvo cierre o toque de queda |
| Oleadas | El objetivo varía ±1 cada 45–90 min TSO en solares comunitarios |
| Elección de visitante | Ponderada: más peso a amigos del jugador y menos a quien estuvo hace poco |

---

## 3. Apoyo social no intrusivo ("greening")

### 3.1 Por qué unas interrumpen y otras no **[BHAV]**

- **Social de 1 Sim:** solo se ejecuta en quien la lanza. Al terminar, un árbol auxiliar suma `Social` y relación al receptor. La cola del receptor no interviene.
- **Social de 2 Sims:** además inserta en el receptor la mitad "Person B" con prioridad `UserDriven`, que desplaza su acción y puede pedir aceptar o rechazar.

El menú real está en `templateperson.iff` (GUID `0x7FD96B54`, TTAB 130). No existe `person.iff`.

### 3.2 Veredicto de las cuatro que pediste

| Social | Veredicto | Motivo |
|---|---|---|
| **Applaud** (TTA 123) | ✅ No intrusiva | +15 `Social`, relación +1/0. Sin requisitos relevantes. **Opción principal** |
| **Serenade** (TTA 48) | ✅ No intrusiva | +15 `Social`, relación +10 STR / +3 LTR para ambos. El emisor necesita Creatividad ≥ 800: con 799 no aparece y con 800 sí **[VM]** |
| **Cheer Up** (TTA 49) | ❌ Descartada | Es de 2 Sims: empuja "Be Cheered Up" al receptor. Además exige amigos al emisor |
| **Admire** | ❌ No existe | No está en el menú entre Sims; la palabra solo aparece en objetos decorativos |

### 3.3 Prueba en VM

**Condiciones [VM]:** jugador en reposo, sentado, jugando al ajedrez, practicando discurso (Carisma), estudiando cocina sentado y haciendo ejercicio. Se comprobó que no cambiaran la acción activa, el indicador de cancelación ni la posición, y que `Social` subiera.

| TTA | Interacción | `Social` del jugador | Duración (ticks) | ¿Interrumpió? |
|--:|---|--:|--:|:-:|
| 123 | React/Applaud | **+15** | 193–228 | No (6/6) |
| 48 | Romance/Serenade | **+15** | 356–714 | No (6/6) |
| 125 | React/Laugh | +10 | 155–172 | No (6/6) |
| 124 | React/Giggle | +5 | 88–96 | No (6/6) |
| 36 | Greet/Wave | +5 | 114 | No (6/6) |
| 34 / 35 | Greet/Bow, Salute | +5 | 96–118 | No (6/6) |
| 46 | Romance/Blow a Kiss | +5 | 126–138 | No (6/6) |
| 178 | Nice/Talk To (versión de 1 Sim) | +5 | 146–172 | No (3/3) |
| 177 | Nice/Whisper (versión de 1 Sim) | +5 | 300–308 | No (3/3) |
| 50 | Nice/Compliment | +4 | — | **Sí, canceló la acción** |
| 61 | Nice/Hug | +2 | — | **Sí, canceló la acción** |
| 60 | Greet/Handshake | +2 | — | **Sí, canceló la acción** |

- 177 y 178 solo aparecieron con el jugador sentado. Son la alternativa del juego cuando la versión de 2 Sims no está disponible.
- `Worship` (128) es de 1 Sim por BHAV y da +15, pero no apareció en el menú durante la prueba. Queda fuera.
- `Cheer Up` no llegó a aparecer en el menú; su descarte se basa en el BHAV.
- **Sin probar:** jugador pintando (el Sim no llegó a empezar en mi montaje), durmiendo, en la ducha o en un EOD.

### 3.4 Requisitos exactos **[BHAV]**

- Sin STR ni LTR mínimo, sin restricción de categoría de solar y sin restricción de rol.
- El emisor debe estar de pie. **La postura del receptor no se comprueba.**
- Ambos se comprueban contra la lista de ignorados.
- El emisor busca sitio delante del receptor o cerca; si no lo encuentra, termina sin efecto.

### 3.5 Diseño de `SocialSupportPlanner` **[Propuesta]**

**Cuándo.** Se activa con `Social <= 10` y para al llegar a `50` (histéresis). Es urgente con `Social <= -40`.

**Quién.** Un NPC en reposo, de pie, en el mismo nivel, a 12 casillas o menos, sin necesidades urgentes y sin tareas de mantenimiento, comida pendiente o sesión cooperativa. Orden: residente amigo, vecino amigo, residente, resto con relación no negativa.

**Qué.**

| Situación | Elección |
|---|---|
| Emisor con Creatividad ≥ 800 y STR ≥ 40, sin serenata en esta visita | `Serenade` (48) |
| Caso general | `Applaud` (123), sobre todo si el jugador entrena una habilidad |
| Alternancia | `Laugh` (125); `Talk To` (178) si está disponible |
| Excluidas por tono | `Blow a Kiss`, `Cat Call`, `Whisper`, `Worship` |

**Ritmo.**

| Límite | Valor |
|---|---|
| Por jugador | 1.800 ticks (12 min TSO); 900 si es urgente; siempre ≥ 20 s reales |
| Por NPC | 3.600 ticks |
| `Serenade` | Una por NPC y visita |
| Simultáneas | Una por jugador |

El límite de `Serenade` importa para el equilibrio: da +10 STR / +3 LTR, y el multiplicador de amistad (`2x` por defecto) también actúa en `VMRelationship`. Sin tope sería un atajo para hacer amigos. `Applaud` apenas mueve la relación.

**Cuándo no.** Jugador durmiendo, en cama, baño o ducha, en un EOD o diálogo, con otra social pendiente, caminando o saliendo del solar. `IsCriticalPrivateHumanAction` sirve de base, pero también bloquea con higiene, vejiga o energía bajas; hace falta un predicado propio `CanReceiveSocialSupport` sin esa parte.

**Seguridad de la orden.**
1. **Lista blanca por número de TTA (`48, 123, 125, 178`), nunca por nombre.** "Nice/Talk To" existe dos veces: `155` interrumpe y `178` no.
2. Confirmar que ese TTA está en `GetPieMenu`. Las órdenes del servidor (`FromNet = false`) se saltan `Verify`.
3. Guardar y restaurar `RandomSeed`, `TempRegisters`, `TempXL` y `HideInteraction` en `try/finally`.
4. **Límite propio de 1.200 ticks.** `HandleReactiveState` nunca cancela acciones dirigidas a un humano, así que una serenata atascada no tendría vigilante. El máximo observado fue 714.

**Riesgo residual.** Un NPC que no encuentra paso puede pedir a otro Sim que se aparte (`VMRoutingFrame.cs`, L887–909). No ocurrió en las 6 situaciones y ya es posible hoy con cualquier NPC que camine. Se cubrirá con una prueba en pasillo estrecho.

### 3.6 Opción propia

Recomiendo una casilla nueva, **"Apoyo social (aplausos y serenatas)"** (`EnableSocialSupport`, activada por defecto), separada de "Iniciativa social de NPCs" (`NpcAllowSocialInit`). La existente usa sociales de 2 Sims, que sí interrumpen. Así se puede tener apoyo sin saludos que corten la actividad.

---

## 4. Fluidez de la IA

### 4.1 Diagnóstico

| Observación | Evidencia | Prioridad |
|---|---|---|
| **Actividades sin fin.** Los NPCs siguen leyendo, jugando o mirando un objeto sin decidir de nuevo | **[VM]** 0–3 decisiones en 10.800 ticks con 4–14 NPCs | **Alta** |
| El vigilante de atascos hace de rotación: corta a los 5.400 ticks y ≥ 45 s reales, y veta el objeto 9.000 ticks | **[Código]** `NpcAutonomyBrain.cs` L400–422 | **Alta** |
| Paseo en rebaño: el ancla es el primer avatar distinto de sí mismo, a ±8 casillas y siempre en la planta 1 | **[Código]** `ChooseWanderGoto`, L2149 | Media |
| Siempre los mismos muebles: recorre `vm.Entities` desde el principio y para a los 40 | **[Código]** `EvaluateNonAutonomyFurniture`, L1195 | Media |
| Penalización por repetición solo individual | **[Código]** `ChooseBestObjectInteraction`, L815 | Media |
| Una decisión cada 300 ms reales | **[VM]** no frena en régimen estable | Baja |

**Matiz sobre las actividades sin fin.** Mi prueba corre mucho más rápido que el tiempo real, así que los 45 s reales del vigilante nunca se cumplieron. En una partida la actividad se cortaría a los 36 min TSO a `1x`, o a los 54 a `3x`. El problema existe, pero menos extremo que en la medición.

**Los 300 ms no son el cuello de botella.** Con 14 NPCs exigentes, la espera media en reposo fue de 278 ticks al ritmo de `3x` y de 252 al ritmo de `1x`, coherente con las pausas ya programadas. Solo pesaría en ráfagas: 14 NPCs libres a la vez a `3x` tardarían unos 4,2 s en decidir todos.

### 4.2 Pensamiento escalonado **[Propuesta]**

- Conservar el turno rotatorio (`_roundRobinIndex`) y **una decisión por tick como máximo**.
- Intervalo real adaptable: 300 ms con hasta 4 NPCs en espera, 150 ms con 5–9 y 100 ms con 10 o más.
- Primero quien tenga una necesidad urgente y después quien lleve más tiempo esperando.
- Desfase inicial aleatorio por NPC.
- Repartir `HandleReactiveState`: hoy recorre a todos en el mismo tick cada 15; bastaría `id % 15`.

### 4.3 Duración natural de cada actividad **[Propuesta]**

| Actividad | Duración | Al terminar |
|---|---|---|
| Ocio (leer, jugar, mirar, sofá) | 1.200–3.000 ticks (8–20 min TSO) | Cancelación normal, **sin vetar el objeto** |
| Habilidad | 2.700–5.400 ticks | Igual |
| Imitación del jugador | Mientras siga el jugador | Sin límite propio |
| Comer, baño, ducha, dormir, mantenimiento, EOD | Sin límite nuevo | Lógica actual |

El vigilante de 5.400 ticks queda solo para atascos reales.

### 4.4 Congestión en objetos y puertas **[Propuesta]**

- **Reservas:** ampliar `CollectNpcObjectUsageCounts` (L1131), que ya suma uso, cola y destino pendiente. Un NPC como máximo por baño, ducha o nevera. Si hay cola, buscar otro objeto o esperar 150–300 ticks.
- **Prioridad del jugador:** con un único baño o nevera libre, los NPCs sin necesidad urgente lo dejan disponible.
- **Reparto por habitación:** restar puntuación por cada NPC a 3 casillas o menos del destino.
- **Puertas:** no enviar más de 2 NPCs por segundo simulado hacia la misma habitación. El motor ya resuelve los cruces y no hay que tocarlo.
- **Fallo de ruta:** veto corto (900 ticks) para ese NPC y objeto.

### 4.5 Variedad **[Propuesta]**

- **Memoria del grupo:** las últimas 8 actividades del solar restan puntuación a esa categoría para todos.
- **Paseo por zonas:** habitación al azar ponderada por poca ocupación, en cualquier planta accesible. El jugador solo es el ancla en 1 de cada 4 paseos.
- **Muebles:** guardar un cursor y continuar desde la última posición revisada.
- **Personalidad:** ampliar los 3 rasgos (`Sociable`, `Curious`, `Relaxed`) con `Artistic`, `Handy` y `Active`, deducidos de la habilidad más alta y sin columnas nuevas en SQLite.
- **Caché por GUID** para `GetObjectSearchText` y `ClassifyCoopStation`, que crean cadenas en cada llamada.

---

## 5. Plan de implementación

### 5.1 Fase 4A — Población

| Archivo | Cambio |
|---|---|
| `tso.common/SoloOfflineConfig.cs` | `NpcDensity`, recorte y `Clone()` |
| `FSO.Server/Utils/SoloNpcSeeder.cs` | 28 presets con IDs fijos, `ResolveCatalogTarget`, migración por nombre y reparación |
| `FSO.Server/Servers/Lot/Domain/NpcPopulationPolicy.cs` (nuevo) | Funciones puras: objetivo por categoría, huecos, madrugada, capacidad y ritmo de llegadas |
| `FSO.Server/Servers/Lot/Domain/LotNpcManager.cs` | Usar la política, llegadas y salidas escalonadas, selección ponderada, corrección de `_residentPoolExhausted` |
| `FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` | Duración natural de actividades (4.3) |
| `tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` | Selector de densidad y nuevo reparto de filas |

La duración natural entra en 4A porque, sin ella, más población solo significa más Sims parados.

### 5.2 Fase 4B — Vida social y fluidez

| Archivo | Cambio |
|---|---|
| `tso.common/SoloOfflineConfig.cs` | `EnableSocialSupport` y `Clone()` |
| `FSO.Server/Servers/Lot/Domain/SocialSupportPlanner.cs` (nuevo) | Umbrales, enfriamientos y elección de emisor y social |
| `FSO.Server/Servers/Lot/Domain/LotNpcManager.cs` | Llamada al planificador, límite de 1.200 ticks, turnos adaptables |
| `FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` | `CanReceiveSocialSupport`, paseo por zonas, memoria de grupo, cursor de muebles, reservas y rasgos |
| `tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` | Casilla de apoyo social |

Ningún cambio toca `tso.simantics` ni añade comandos de red.

### 5.3 Diálogo de opciones

De 9 casillas y 2 selectores se pasa a **10 casillas y 3 selectores**. Con el espaciado actual mediría 554/598 px, muy justo para una ventana de 600 px. Compactando:

| Elemento | Hoy | Propuesto |
|---|---|---|
| Casillas | `Y = 72`, paso 30 | `Y = 72`, paso **28** (última en `324`) |
| Selectores | `350`, `386` | `358` Densidad, `392` Amistades, `426` Habilidades |
| Nota de `events.json` | `426` | `464` |
| Tamaño | `470x488` / `470x532` | `470x526` / `470x568` |

- "Apoyo social" va justo debajo de "Iniciativa social de NPCs".
- El botón de densidad necesita más ancho para "Animado": `96` px en `X = 342`. `AddCycleRow` recibirá el ancho como parámetro.
- Ambas opciones se atenúan si "Vecinos NPC autónomos" está desactivado.
- 4A deja ya las posiciones calculadas a partir de constantes; 4B solo añade una fila.

### 5.4 Pruebas nuevas en `FSO.SoloOffline.Tests`

**4A — Unit**
- `NpcDensity`: valor por defecto, JSON ida y vuelta, fuera de rango y `Clone()`.
- `ComputeNpcSlots`: todas las categorías y densidades con 0 a 24 humanos; nunca negativo ni mayor que 14; `Normal` igual a los topes actuales.
- Seeder: base con 8 vecinos → 28; segunda ejecución sin cambios; mismos `avatar_id`, relaciones y datos en los 8; `NpcCatalogSize = 8` guardado; corte a mitad; nombre repetido; ningún `budget < 5000`; ninguna cabeza ni cuerpo repetidos entre los 20 nuevos.

**4A — Headless**
- Los 28 aspectos existen con sus 3 tonos de piel.
- Llegadas escalonadas hasta 14, sin dos en el mismo tick, y bajada de densidad gradual.
- Segundo humano: siguen marchándose todos (invariante actual).
- **Estabilidad con alta densidad:** 14 NPCs, 10.800 ticks a `6x`. Sin excepciones, nunca más de 14, máximo una decisión por tick, todos los NPCs con al menos 2 actividades distintas y cierre sin NPCs en el `.fsov`.
- **Benchmark** `Level=Benchmark`, separado de la suite: informa de media, p95 y máximo. Solo falla con un umbral amplio (media de `LotNpcManager.Tick` > 1 ms) para no depender del equipo.

**4B — Unit**
- Histéresis 10/50, urgencia, enfriamientos simulados y reales, una serenata por visita, orden de emisores.
- La lista blanca acepta `48, 123, 125, 178` y rechaza `49, 50, 60, 61, 155, 156`.

**4B — Headless**
- `Applaud` y `Serenade` con el jugador en las 6 situaciones ya probadas **y pintando**: mismo UID de acción, misma cola, misma posición y +15.
- Creatividad 799 frente a 800.
- Contraprueba: `Compliment` sí cambia la acción.
- Sin apoyo durante sueño, ducha o EOD; cancelación a los 1.200 ticks; pasillo estrecho.
- Un solo baño con 14 NPCs: nunca más de uno en cola.

Cierre de cada sub-bloque: suite completa (186 pruebas de base según `CLAUDE.md`) y las dos compilaciones Release.

### 5.5 Riesgos

| Riesgo | Mitigación |
|---|---|
| Tirones en el cliente con "Lleno" | Probar en partida; `Animado` por defecto |
| Amistades demasiado rápidas | Tope de serenatas y `Applaud` como opción principal |
| Primer arranque tras migrar | Copia manual previa y pruebas sobre base temporal |
| Pocos visitantes disponibles con 14 + 3 bots | 28 en catálogo; si faltan, entran menos |

---

## 6. Alcance de esta auditoría

- **Hecho:** lectura del código y de los BHAV reales, prueba social en 6 situaciones, medición de CPU en un lote y verificación de los IDs de apariencia.
- **No hecho:** compilaciones Release, suite de pruebas del proyecto, prueba en el cliente gráfico ni en otros solares.
- Las herramientas de medición están fuera del repositorio, en una carpeta temporal. No se abrió ni modificó ningún archivo real de la partida.
