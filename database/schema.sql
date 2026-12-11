-- =====================================================================
-- House Vegas — esquema MySQL 8 (fuente única)
-- La API lo ejecuta al arrancar (idempotente). También puede correrse
-- a mano en MySQL Workbench sobre la base `house_vegas`.
--
-- Convenciones (espejo de app/lib/data/local/db.dart):
--   id              CHAR(36) UUID generado en el cliente (PK en ambos lados)
--   version         versión global asignada por el servidor (cursor de pull)
--   last_device_id  último dispositivo que escribió la fila (control de conflicto)
--   *_at            DATETIME(3) en UTC; deleted_at = borrado lógico
--   *_cents         BIGINT, céntimos de PEN (nunca float)
--   enums           texto con el nombre del enum de Dart (camelCase)
-- =====================================================================

-- ---------- sincronización ----------

CREATE TABLE IF NOT EXISTS sync_counter (
  id    TINYINT PRIMARY KEY,
  value BIGINT  NOT NULL
);
INSERT IGNORE INTO sync_counter (id, value) VALUES (1, 0);

CREATE TABLE IF NOT EXISTS processed_mutations (
  idempotency_key CHAR(36)    PRIMARY KEY,
  entity          VARCHAR(40) NOT NULL,
  entity_id       CHAR(36)    NOT NULL,
  version         BIGINT      NOT NULL,
  device_id       VARCHAR(64) NOT NULL,
  processed_at    DATETIME(3) NOT NULL DEFAULT (UTC_TIMESTAMP(3))
);

-- ---------- usuarios (login de la app) ----------
-- El primer administrador se crea al arrancar desde Admin:Username / Admin:Password.

CREATE TABLE IF NOT EXISTS users (
  id            CHAR(36)     PRIMARY KEY,
  username      VARCHAR(40)  NOT NULL UNIQUE,
  password_hash VARCHAR(200) NOT NULL,                -- pbkdf2$iteraciones$sal$hash
  role          VARCHAR(10)  NOT NULL CHECK (role IN ('admin', 'operator')),
  active        BOOLEAN      NOT NULL DEFAULT TRUE,
  created_at    DATETIME(3)  NOT NULL DEFAULT (UTC_TIMESTAMP(3))
);

-- ---------- habitaciones (piso 1..6) ----------

CREATE TABLE IF NOT EXISTS rooms (
  id                 CHAR(36)    PRIMARY KEY,
  version            BIGINT      NOT NULL,
  last_device_id     VARCHAR(64) NOT NULL,
  created_at         DATETIME(3) NOT NULL,
  updated_at         DATETIME(3) NOT NULL,
  deleted_at         DATETIME(3) NULL,
  floor              SMALLINT    NOT NULL CHECK (floor BETWEEN 1 AND 6),
  code               VARCHAR(20) NOT NULL,
  type               VARCHAR(50) NOT NULL DEFAULT '',
  monthly_rate_cents BIGINT      NULL CHECK (monthly_rate_cents >= 0),
  nightly_rate_cents BIGINT      NULL CHECK (nightly_rate_cents >= 0),
  hourly_rate_cents  BIGINT      NULL CHECK (hourly_rate_cents >= 0),
  block_status       VARCHAR(30) NULL CHECK (block_status IN ('cleaningOrTurnover', 'maintenance', 'outOfService')),
  notes              TEXT        NOT NULL,
  -- código único entre habitaciones no borradas (MySQL no tiene índices parciales)
  active_code        VARCHAR(20) AS (IF(deleted_at IS NULL, code, NULL)) STORED UNIQUE,
  INDEX ix_rooms_version (version)
);

-- ---------- ocupantes (titular del contrato) ----------

CREATE TABLE IF NOT EXISTS occupants (
  id             CHAR(36)     PRIMARY KEY,
  version        BIGINT       NOT NULL,
  last_device_id VARCHAR(64)  NOT NULL,
  created_at     DATETIME(3)  NOT NULL,
  updated_at     DATETIME(3)  NOT NULL,
  deleted_at     DATETIME(3)  NULL,
  full_name      VARCHAR(150) NOT NULL,
  doc_type       VARCHAR(10)  NOT NULL DEFAULT 'DNI',
  doc_number     VARCHAR(20)  NOT NULL,
  phone          VARCHAR(30)  NOT NULL DEFAULT '',
  email          VARCHAR(120) NOT NULL DEFAULT '',
  active_doc     VARCHAR(32)  AS (IF(deleted_at IS NULL, CONCAT(doc_type, ':', doc_number), NULL)) STORED UNIQUE,
  INDEX ix_occupants_version (version)
);

-- ---------- contratos / estadías ----------
-- La regla "sin contratos RESERVED/ACTIVE superpuestos en la misma habitación"
-- se valida en la API dentro de una transacción con SELECT ... FOR UPDATE (H3).

CREATE TABLE IF NOT EXISTS contracts (
  id             CHAR(36)    PRIMARY KEY,
  version        BIGINT      NOT NULL,
  last_device_id VARCHAR(64) NOT NULL,
  created_at     DATETIME(3) NOT NULL,
  updated_at     DATETIME(3) NOT NULL,
  deleted_at     DATETIME(3) NULL,
  room_id        CHAR(36)    NOT NULL,
  occupant_id    CHAR(36)    NOT NULL,
  status         VARCHAR(20) NOT NULL CHECK (status IN ('reserved', 'active', 'ended', 'cancelled')),
  billing_cycle  VARCHAR(20) NOT NULL CHECK (billing_cycle IN ('monthly', 'nightly', 'hourly')),
  start_at       DATETIME(3) NOT NULL,
  end_at         DATETIME(3) NULL,               -- NULL = alquiler sin fecha de fin
  rate_cents     BIGINT      NOT NULL CHECK (rate_cents >= 0),
  deposit_cents  BIGINT      NOT NULL DEFAULT 0 CHECK (deposit_cents >= 0),
  checked_in_at  DATETIME(3) NULL,
  checked_out_at DATETIME(3) NULL,
  due_day        TINYINT     NULL CHECK (due_day BETWEEN 1 AND 31),   -- día de pago mensual (NULL = día de inicio)
  CONSTRAINT ck_contracts_range CHECK (end_at IS NULL OR end_at > start_at),
  CONSTRAINT fk_contracts_room     FOREIGN KEY (room_id)     REFERENCES rooms (id),
  CONSTRAINT fk_contracts_occupant FOREIGN KEY (occupant_id) REFERENCES occupants (id),
  INDEX ix_contracts_room_status (room_id, status),
  INDEX ix_contracts_version (version)
);

-- ---------- libro de cargos y pagos (solo inserciones) ----------
-- Una corrección es una fila nueva con voids_*_id apuntando a la original.
-- Saldo del contrato = Σ cargos no anulados − Σ pagos no anulados.
-- Un pago puede apuntar a un cargo (charge_id); el resto se aplica al vencimiento más antiguo.
-- Lo único editable de un cargo es due_date (prórroga).

CREATE TABLE IF NOT EXISTS charges (
  id              CHAR(36)     PRIMARY KEY,
  version         BIGINT       NOT NULL,
  last_device_id  VARCHAR(64)  NOT NULL,
  created_at      DATETIME(3)  NOT NULL,
  updated_at      DATETIME(3)  NOT NULL,
  deleted_at      DATETIME(3)  NULL,
  contract_id     CHAR(36)     NOT NULL,
  type            VARCHAR(20)  NOT NULL CHECK (type IN ('rent', 'deposit', 'utility', 'penalty', 'other')),
  period          VARCHAR(7)   NOT NULL DEFAULT '',   -- YYYY-MM
  amount_cents    BIGINT       NOT NULL CHECK (amount_cents > 0),
  due_date        DATETIME(3)  NULL,
  description     VARCHAR(250) NOT NULL DEFAULT '',
  voids_charge_id CHAR(36)     NULL UNIQUE,
  CONSTRAINT fk_charges_contract FOREIGN KEY (contract_id)     REFERENCES contracts (id),
  CONSTRAINT fk_charges_voids    FOREIGN KEY (voids_charge_id) REFERENCES charges (id),
  INDEX ix_charges_contract (contract_id),
  INDEX ix_charges_version (version)
);

CREATE TABLE IF NOT EXISTS payments (
  id               CHAR(36)     PRIMARY KEY,
  version          BIGINT       NOT NULL,
  last_device_id   VARCHAR(64)  NOT NULL,
  created_at       DATETIME(3)  NOT NULL,
  updated_at       DATETIME(3)  NOT NULL,
  deleted_at       DATETIME(3)  NULL,
  contract_id      CHAR(36)     NOT NULL,
  amount_cents     BIGINT       NOT NULL CHECK (amount_cents > 0),
  method           VARCHAR(20)  NOT NULL CHECK (method IN ('cash', 'transfer', 'yapePlin', 'card')),
  paid_at          DATETIME(3)  NOT NULL,
  reference        VARCHAR(100) NOT NULL DEFAULT '',
  voids_payment_id CHAR(36)     NULL UNIQUE,
  charge_id        CHAR(36)     NULL,                 -- cargo al que se aplica (NULL = al más antiguo)
  CONSTRAINT fk_payments_contract FOREIGN KEY (contract_id)      REFERENCES contracts (id),
  CONSTRAINT fk_payments_charge   FOREIGN KEY (charge_id)        REFERENCES charges (id),
  CONSTRAINT fk_payments_voids    FOREIGN KEY (voids_payment_id) REFERENCES payments (id),
  INDEX ix_payments_contract (contract_id),
  INDEX ix_payments_version (version)
);

-- ---------- medidores ----------

CREATE TABLE IF NOT EXISTS meter_readings (
  id             CHAR(36)    PRIMARY KEY,
  version        BIGINT      NOT NULL,
  last_device_id VARCHAR(64) NOT NULL,
  created_at     DATETIME(3) NOT NULL,
  updated_at     DATETIME(3) NOT NULL,
  deleted_at     DATETIME(3) NULL,
  room_id        CHAR(36)    NOT NULL,
  meter          VARCHAR(20) NOT NULL CHECK (meter IN ('electric', 'water')),
  value_milli    BIGINT      NOT NULL CHECK (value_milli >= 0),   -- kWh o m³ × 1000
  read_at        DATETIME(3) NOT NULL,
  CONSTRAINT fk_meter_readings_room FOREIGN KEY (room_id) REFERENCES rooms (id),
  INDEX ix_meter_readings_room (room_id, meter, read_at),
  INDEX ix_meter_readings_version (version)
);

-- ---------- mantenimiento ----------

CREATE TABLE IF NOT EXISTS maintenance_tickets (
  id             CHAR(36)     PRIMARY KEY,
  version        BIGINT       NOT NULL,
  last_device_id VARCHAR(64)  NOT NULL,
  created_at     DATETIME(3)  NOT NULL,
  updated_at     DATETIME(3)  NOT NULL,
  deleted_at     DATETIME(3)  NULL,
  room_id        CHAR(36)     NOT NULL,
  title          VARCHAR(150) NOT NULL,
  description    TEXT         NOT NULL,
  priority       VARCHAR(10)  NOT NULL CHECK (priority IN ('low', 'medium', 'high')),
  status         VARCHAR(20)  NOT NULL CHECK (status IN ('open', 'inProgress', 'resolved', 'cancelled')),
  blocks_room    BOOLEAN      NOT NULL DEFAULT FALSE,
  resolved_at    DATETIME(3)  NULL,
  CONSTRAINT fk_tickets_room FOREIGN KEY (room_id) REFERENCES rooms (id),
  INDEX ix_tickets_room_status (room_id, status),
  INDEX ix_tickets_version (version)
);

-- ---------- migraciones de bases existentes ----------
-- CREATE TABLE IF NOT EXISTS no agrega columnas nuevas: Db.cs aplica los ALTER faltantes
-- (contracts.due_day, payments.charge_id) consultando information_schema.
