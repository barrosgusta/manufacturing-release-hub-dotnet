resource "azurerm_user_assigned_identity" "workload" {
  for_each            = toset(["portal", "worker", "mock-erp", "migrate"])
  name                = "id-${local.prefix}-${each.key}"
  location            = var.location
  resource_group_name = azurerm_resource_group.hub.name
  tags                = local.tags
}

resource "azurerm_role_assignment" "pull" {
  for_each             = azurerm_user_assigned_identity.workload
  principal_id         = each.value.principal_id
  principal_type       = "ServicePrincipal"
  role_definition_name = "AcrPull"
  scope                = azurerm_container_registry.hub.id
}

locals {
  # Secret values are created outside Terraform after the vault exists.
  secrets = {
    portal = {
      ConnectionStrings__hubdb = "hub-runtime"
      Entra__ClientSecret      = "portal-client"
    }
    worker = {
      ConnectionStrings__hubdb = "hub-runtime"
    }
    mock-erp = {
      ConnectionStrings__erpdb = "erp-runtime"
    }
    migrate = {
      ConnectionStrings__hubdb = "hub-migrator"
    }
  }
  grants = flatten([
    for workload, bindings in local.secrets : [
      for secret in values(bindings) : { workload = workload, secret = secret }
    ] if workload == "migrate" ? var.migration_digest != null : var.runtime != null
  ])
}

resource "azurerm_role_assignment" "read" {
  for_each             = { for grant in local.grants : "${grant.workload}/${grant.secret}" => grant }
  principal_id         = azurerm_user_assigned_identity.workload[each.value.workload].principal_id
  principal_type       = "ServicePrincipal"
  role_definition_name = "Key Vault Secrets User"
  scope                = "${azurerm_key_vault.hub.id}/secrets/${each.value.secret}"
}
