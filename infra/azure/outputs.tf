output "registry" {
  value = azurerm_container_registry.hub.login_server
}

output "vault_uri" {
  value = azurerm_key_vault.hub.vault_uri
}

output "postgres_host" {
  value = azurerm_postgresql_flexible_server.hub.fqdn
}

output "portal_origin" {
  description = "Private origin for configuring both OIDC callbacks before enabling the portal."
  value       = "https://${local.portal_host}"
}

output "migration_job" {
  value = one(azurerm_container_app_job.migrate[*].name)
}
