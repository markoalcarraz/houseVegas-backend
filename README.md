# House Vegas — Backend (.NET 10 + MySQL)

API de sincronización para la app Flutter ([houseVegas-flutter](https://github.com/markoalcarraz/houseVegas-flutter)).
La app trabaja offline en SQLite y llama a esta API solo cuando el usuario pulsa **Sincronizar**.

## Endpoints (header `X-Api-Key` obligatorio en `/api/*`)

| Método | Ruta | Descripción |
|---|---|---|
| GET | `/health` | Estado |
| POST | `/api/sync/push` | `{ deviceId, mutations: [{ idempotencyKey, entity, entityId, op, baseVersion, payload }] }` → resultado por mutación: `applied` / `duplicate` / `conflict` (con `serverRow`) / `rejected` (con `error`) |
| GET | `/api/sync/pull?since={cursor}&limit=500` | `{ changes: [{ entity, data }], cursor, hasMore }` |

## Reglas de sincronización

- Mutaciones procesadas en orden, cada una en su transacción.
- `idempotencyKey` ya procesada → `duplicate` con la versión original (reintentar nunca duplica).
- `version` global monótona (`sync_counter`) = cursor de pull; el bloqueo de la fila contador
  serializa escrituras, así ningún cambio queda detrás de un cursor ya leído.
- Conflicto si la fila cambió desde `baseVersion` **y** el último escritor fue otro dispositivo.
- Validación del servidor = autoridad (espejo de `lib/domain/rules.dart`). Código de habitación único entre no borradas (columna generada `active_code`).
- Borrado lógico (`deleted_at`). Fechas en UTC, JSON en milisegundos epoch, dinero en céntimos (PEN).

## Desarrollo

```bash
cd HouseVegas.Api
dotnet user-secrets set "ConnectionStrings:Default" "Server=localhost;Port=3306;Database=house_vegas;User ID=root;Password=TU_PASSWORD"
dotnet run                     # crea la BD y tablas si no existen; http://localhost:5209
```

Para que un celular en la misma red llegue a la API: `dotnet run --urls http://0.0.0.0:5209`
(emulador Android: `http://10.0.2.2:5209`).

## Tests

```bash
dotnet test                                      # unitarios
# integración contra MySQL (¡borra y recrea la BD indicada!):
HOUSEVEGAS_TEST_DB="Server=localhost;Database=house_vegas_test;User ID=root;Password=..." dotnet test
```
