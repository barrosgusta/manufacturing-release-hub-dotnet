# Creating this job never runs a migration. Invoke it separately and verify its exit code.
resource "azurerm_container_app_job" "migrate" {
  count                        = var.migration_digest == null ? 0 : 1
  name                         = "${local.prefix}-migrate"
  location                     = var.location
  resource_group_name          = azurerm_resource_group.hub.name
  container_app_environment_id = azurerm_container_app_environment.hub.id
  workload_profile_name        = "Consumption"
  replica_timeout_in_seconds   = 600
  replica_retry_limit          = 0
  tags                         = local.tags

  manual_trigger_config {
    parallelism              = 1
    replica_completion_count = 1
  }

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.workload["migrate"].id]
  }
  registry {
    server   = azurerm_container_registry.hub.login_server
    identity = azurerm_user_assigned_identity.workload["migrate"].id
  }
  secret {
    name                = local.secrets.migrate.ConnectionStrings__hubdb
    identity            = azurerm_user_assigned_identity.workload["migrate"].id
    key_vault_secret_id = "${trimsuffix(azurerm_key_vault.hub.vault_uri, "/")}/secrets/${local.secrets.migrate.ConnectionStrings__hubdb}"
  }

  template {
    container {
      name   = "migrate"
      image  = "${azurerm_container_registry.hub.login_server}/portal@${var.migration_digest}"
      args   = ["--migrate"]
      cpu    = 0.5
      memory = "1Gi"
      env {
        name        = "ConnectionStrings__hubdb"
        secret_name = local.secrets.migrate.ConnectionStrings__hubdb
      }
      # Uses the same database grants as Compose, independent of demo authentication.
      env {
        name  = "Database__GrantDemoAccess"
        value = "true"
      }
    }
  }

  depends_on = [
    azurerm_postgresql_flexible_server_database.hub,
    azurerm_private_endpoint.services,
    azurerm_role_assignment.pull,
    azurerm_role_assignment.read
  ]
}
