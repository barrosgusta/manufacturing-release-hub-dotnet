-- Run once on a fresh demo volume. Only the schema owner applies hub migrations.
\getenv migrator_password RELEASE_MIGRATOR_PASSWORD
\getenv hub_password RELEASE_HUB_PASSWORD
\getenv erp_password RELEASE_ERP_PASSWORD

CREATE ROLE hub_migrator LOGIN PASSWORD :'migrator_password';
CREATE ROLE hub_runtime LOGIN PASSWORD :'hub_password';
CREATE ROLE mock_erp LOGIN PASSWORD :'erp_password';
CREATE DATABASE release_hub OWNER hub_migrator;
CREATE DATABASE mock_erp OWNER mock_erp;
REVOKE CONNECT ON DATABASE release_hub, mock_erp FROM PUBLIC;
GRANT CONNECT ON DATABASE release_hub TO hub_migrator, hub_runtime;
GRANT CONNECT ON DATABASE mock_erp TO mock_erp;
