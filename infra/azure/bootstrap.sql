-- Run with psql as the sandbox administrator on a dedicated, newly provisioned server.
-- Terraform creates both databases. This step provisions roles without passwords.
\set ON_ERROR_STOP on
SELECT format('CREATE ROLE %I LOGIN', role_name)
FROM (VALUES ('hub_migrator'), ('hub_runtime'), ('mock_erp')) roles(role_name)
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name)
\gexec

REVOKE CONNECT ON DATABASE release_hub, mock_erp FROM PUBLIC;
GRANT CONNECT ON DATABASE release_hub TO hub_migrator, hub_runtime;
GRANT CONNECT ON DATABASE mock_erp TO mock_erp;

\connect release_hub
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE, CREATE ON SCHEMA public TO hub_migrator;
GRANT USAGE ON SCHEMA public TO hub_runtime;

\connect mock_erp
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE, CREATE ON SCHEMA public TO mock_erp;
