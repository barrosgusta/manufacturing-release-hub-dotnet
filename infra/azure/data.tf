resource "azurerm_postgresql_flexible_server" "hub" {
  name                              = "pg-${local.prefix}"
  resource_group_name               = azurerm_resource_group.hub.name
  location                          = var.location
  version                           = "18"
  sku_name                          = "B_Standard_B1ms"
  storage_mb                        = 32768
  backup_retention_days             = 7
  public_network_access_enabled     = false
  delegated_subnet_id               = azurerm_subnet.postgres.id
  private_dns_zone_id               = azurerm_private_dns_zone.hub["postgres"].id
  administrator_login               = "hub_bootstrap"
  administrator_password_wo         = var.postgres_admin_password
  administrator_password_wo_version = var.postgres_password_version
  tags                              = local.tags

  depends_on = [azurerm_private_dns_zone_virtual_network_link.hub["postgres"]]
}

resource "azurerm_postgresql_flexible_server_database" "hub" {
  for_each  = toset(["release_hub", "mock_erp"])
  name      = each.key
  server_id = azurerm_postgresql_flexible_server.hub.id
  charset   = "UTF8"
  collation = "en_US.utf8"
}

resource "azurerm_container_registry" "hub" {
  name                          = "acrmrh${var.suffix}"
  location                      = var.location
  resource_group_name           = azurerm_resource_group.hub.name
  sku                           = "Premium"
  admin_enabled                 = false
  public_network_access_enabled = false
  role_assignment_mode          = "LegacyRegistryPermissions"
  tags                          = local.tags
}

resource "azurerm_key_vault" "hub" {
  name                          = "kv-${local.prefix}"
  resource_group_name           = azurerm_resource_group.hub.name
  location                      = var.location
  tenant_id                     = var.tenant_id
  sku_name                      = "standard"
  rbac_authorization_enabled    = true
  public_network_access_enabled = false
  purge_protection_enabled      = true
  soft_delete_retention_days    = 7
  tags                          = local.tags
}
