# House Vegas — Backend (.NET 10 + MySQL)

API para la app Flutter ([houseVegas-flutter](https://github.com/markoalcarraz/houseVegas-flutter)).
La app trabaja offline en SQLite; usa esta API solo para **iniciar sesión** y cuando el usuario pulsa **Sincronizar**.

## Estructura

```
HouseVegas.slnx                  solución (Visual Studio 2026 / 2022 17.14+)
database/
  schema.sql                     esquema MySQL completo (fuente única, embebido en la API)
HouseVegas.Api/
  Program.cs                     arranque: JWT, roles, CORS, rate limit, rutas
  Db.cs                          crea la BD y ejecuta schema.sql al iniciar
  Auth.cs                        login, usuarios, contraseñas (PBKDF2), admin inicial
  Entities.cs                    entidades sincronizables, mapeo JSON↔columnas, reglas de servidor
  Sync.cs                        POST /api/sync/push, GET /api/sync/pull
  HouseVegas.Api.http            peticiones de prueba para Visual Studio
  appsettings.Development.json   conexión (sin contraseña), clave JWT y admin inicial de desarrollo
HouseVegas.Api.Tests/            xUnit: unitarias + integración contra MySQL
```

## Correr en Visual Studio

1. `git clone https://github.com/markoalcarraz/houseVegas-backend.git` y abrir `HouseVegas.slnx`.
2. Clic derecho en **HouseVegas.Api → Administrar secretos de usuario** y pegar (con tu contraseña de MySQL):
   ```json
   {
     "ConnectionStrings": {
       "Default": "Server=localhost;Port=3306;Database=house_vegas;User ID=root;Password=TU_PASSWORD"
     }
   }
   ```
3. Proyecto de inicio **HouseVegas.Api**, perfil **http** → **F5**. Crea la base `house_vegas`, las tablas
   y el **administrador inicial**, y abre `http://localhost:5209/health`.
4. `HouseVegas.Api.http` tiene peticiones listas (login, usuarios, push, pull).

### Credenciales iniciales (desarrollo)

| Usuario | Contraseña | Rol |
|---|---|---|
| `admin` | `Vegas2026!` | Administrador |

Se crean solo si la tabla `users` está vacía, desde `Admin:Username` / `Admin:Password`.
**Cámbiala** desde la app (Más → Usuarios) y en producción define `Admin__Password` y `Jwt__Key`
como variables de entorno (no en el repositorio).

### Probar desde el celular

La API debe escuchar en la red: `dotnet run --project HouseVegas.Api --urls http://0.0.0.0:5209`
y abrir el puerto 5209 en el Firewall de Windows. En la app, servidor `http://IP_DE_TU_PC:5209`
(emulador Android: `http://10.0.2.2:5209`).

## Roles

| Acción | Operador | Admin |
|---|---|---|
| Ocupantes, contratos, check-in/out, pagos, cargos, lecturas, incidencias | ✔ | ✔ |
| Cambiar bloqueo de habitación (limpieza, mantenimiento…) | ✔ | ✔ |
| Crear / editar / eliminar habitaciones | | ✔ |
| Anular cargos o pagos | | ✔ |
| Gestionar usuarios | | ✔ |

Los roles se validan en el servidor (push y `/api/users`); la app solo oculta lo que no corresponde.

## Base de datos (`database/schema.sql`)

| Tabla | Contenido |
|---|---|
| `users` | usuarios de la app, rol `admin` / `operator`, contraseña PBKDF2 |
| `rooms` | habitaciones, piso 1..6, tarifas mensual/noche/hora, bloqueo manual |
| `occupants` | titular (documento único entre no borrados) |
| `contracts` | contrato/estadía: `monthly`, `nightly`, `hourly`; `reserved/active/ended/cancelled` |
| `charges`, `payments` | libro solo-inserción; anulación vía `voids_*_id` |
| `meter_readings` | lecturas de luz/agua (× 1000) |
| `maintenance_tickets` | incidencias; pueden bloquear la habitación |
| `sync_counter`, `processed_mutations` | versión global e idempotencia |

Fechas en UTC, dinero en céntimos (PEN), borrado lógico (`deleted_at`).

## Endpoints

| Método | Ruta | Auth | Descripción |
|---|---|---|---|
| GET | `/health` | — | Estado |
| POST | `/api/auth/login` | — (10/min por IP) | `{ username, password }` → `{ token, username, role, expiresAt }` (JWT 7 días) |
| GET/POST/PUT | `/api/users[/{id}]` | admin | Listar, crear, cambiar rol/contraseña/activo |
| POST | `/api/sync/push` | token | `{ deviceId, mutations: [...] }` → por mutación `applied` / `duplicate` / `conflict` (+`serverRow`) / `rejected` (+`error`) |
| GET | `/api/sync/pull?since=&limit=` | token | `{ changes: [{ entity, data }], cursor, hasMore }` |

### Reglas del servidor

- Mutaciones en orden, cada una en su transacción; `idempotencyKey` repetida → `duplicate`.
- `version` global monótona = cursor de pull; conflicto solo si la fila cambió desde `baseVersion`
  **y** la escribió otro dispositivo.
- Contratos: sin superposición de reservas/contratos vigentes en la misma habitación (con bloqueo
  `FOR UPDATE` de la habitación), una sola ocupación activa, no ingresar a habitación bloqueada,
  estadías por noche/hora con fecha de fin.
- Cargos y pagos: inmutables (de un cargo solo se puede cambiar `due_date`, la prórroga); anulación
  solo admin, mismo contrato y monto, una vez. Un pago puede apuntar a un cargo (`charge_id`) del mismo contrato.
- Contratos: `due_day` (1–31) define el día de pago mensual.
- Bases creadas antes de estas columnas se actualizan solas al arrancar (`Db.cs` → `ALTER TABLE` si faltan).
- Lecturas: no menores que la anterior del mismo medidor.
- Usuarios desactivados o con rol cambiado pierden el acceso en la siguiente petición.

## Tests

Visual Studio: **Prueba → Ejecutar todas las pruebas**. Consola: `dotnet test`.
Las de integración se omiten salvo que exista `HOUSEVEGAS_TEST_DB` (¡borra y recrea esa base!):

```powershell
$env:HOUSEVEGAS_TEST_DB = "Server=localhost;Database=house_vegas_test;User ID=root;Password=TU_PASSWORD"
dotnet test
```
