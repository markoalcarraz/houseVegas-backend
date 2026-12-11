# House Vegas — Backend (.NET 10 + MySQL)

API de sincronización para la app Flutter ([houseVegas-flutter](https://github.com/markoalcarraz/houseVegas-flutter)).
La app trabaja offline en SQLite y llama a esta API solo cuando el usuario pulsa **Sincronizar**.

## Estructura

```
HouseVegas.slnx                  solución (Visual Studio 2026 / 2022 17.14+)
database/
  schema.sql                     esquema MySQL completo (fuente única, embebido en la API)
HouseVegas.Api/
  Program.cs                     arranque, API key, rutas
  Db.cs                          crea la BD y ejecuta schema.sql al iniciar
  Entities.cs                    entidades sincronizables, mapeo JSON↔columnas, validación
  Sync.cs                        POST /api/sync/push, GET /api/sync/pull
  HouseVegas.Api.http            peticiones de prueba para Visual Studio
  appsettings.Development.json   cadena de conexión (sin contraseña) y ApiKey de desarrollo
HouseVegas.Api.Tests/            xUnit: unitarias + integración contra MySQL
```

## Requisitos

- Visual Studio 2026 (o 2022 17.14+) con la carga **ASP.NET y desarrollo web**, o .NET SDK 10.
- MySQL 8.0.19+ corriendo (servicio `MySQL80`).

## Correr en Visual Studio

1. `git clone https://github.com/markoalcarraz/houseVegas-backend.git` y abrir `HouseVegas.slnx`.
2. Clic derecho en **HouseVegas.Api → Administrar secretos de usuario** y pegar (con tu contraseña):
   ```json
   {
     "ConnectionStrings": {
       "Default": "Server=localhost;Port=3306;Database=house_vegas;User ID=root;Password=TU_PASSWORD"
     }
   }
   ```
   (Los secretos quedan fuera del repositorio. Sin este paso la conexión usa root sin contraseña.)
3. Proyecto de inicio: **HouseVegas.Api**, perfil **http** → **F5**.
   Al arrancar crea la base `house_vegas` y todas las tablas, y abre `http://localhost:5209/health`.
4. Abrir `HouseVegas.Api.http` y pulsar **Enviar solicitud** en cada bloque para probar push/pull.

Por consola: `cd HouseVegas.Api && dotnet run`.

Para que un celular en la misma red llegue a la API: `dotnet run --urls http://0.0.0.0:5209`
(emulador Android: `http://10.0.2.2:5209`). Abre el puerto 5209 en el firewall de Windows.

## Base de datos

`database/schema.sql` crea (idempotente, `CREATE TABLE IF NOT EXISTS`):

| Tabla | Contenido |
|---|---|
| `rooms` | habitaciones, piso 1..6, tarifas mensual/noche/hora, bloqueo manual |
| `occupants` | titular (documento único entre no borrados) |
| `contracts` | contrato/estadía: `monthly`, `nightly`, `hourly`; estado `reserved/active/ended/cancelled` |
| `charges`, `payments` | libro solo-inserción; anulación vía `voids_*_id` |
| `meter_readings` | lecturas de luz/agua (× 1000) |
| `maintenance_tickets` | incidencias, pueden bloquear la habitación |
| `sync_counter`, `processed_mutations` | versión global e idempotencia |

Columnas comunes: `id` (UUID del cliente), `version`, `last_device_id`, `created_at`, `updated_at`, `deleted_at`.
Fechas en UTC, dinero en céntimos (PEN). También se puede ejecutar a mano en MySQL Workbench.

Hoy la API sincroniza **`rooms`**; las demás tablas se habilitan en sus hitos (H3–H5) junto con sus reglas de servidor.

## Endpoints (header `X-Api-Key` obligatorio en `/api/*`)

| Método | Ruta | Descripción |
|---|---|---|
| GET | `/health` | Estado |
| POST | `/api/sync/push` | `{ deviceId, mutations: [{ idempotencyKey, entity, entityId, op, baseVersion, payload }] }` → por mutación: `applied` / `duplicate` / `conflict` (con `serverRow`) / `rejected` (con `error`) |
| GET | `/api/sync/pull?since={cursor}&limit=500` | `{ changes: [{ entity, data }], cursor, hasMore }` |

Reglas:
- Mutaciones en orden, cada una en su transacción. `idempotencyKey` repetida → `duplicate` (nunca duplica).
- `version` global monótona = cursor de pull; el bloqueo de `sync_counter` serializa escrituras para que ningún cambio quede detrás de un cursor ya leído.
- Conflicto solo si la fila cambió desde `baseVersion` **y** el último escritor fue otro dispositivo.
- El servidor valida (espejo de `lib/domain/rules.dart`) y es la autoridad.

## Tests

En Visual Studio: **Prueba → Ejecutar todas las pruebas**. Por consola: `dotnet test`.

Las de integración se omiten salvo que exista la variable `HOUSEVEGAS_TEST_DB`
(¡borra y recrea esa base!):

```powershell
$env:HOUSEVEGAS_TEST_DB = "Server=localhost;Database=house_vegas_test;User ID=root;Password=TU_PASSWORD"
dotnet test
```
