variable "enable_github_publisher" {
  description = "Create a separate GitHub OIDC identity for publishing sandbox images only."
  type        = bool
  default     = false
  nullable    = false
}

resource "azurerm_user_assigned_identity" "publisher" {
  count               = var.enable_github_publisher ? 1 : 0
  name                = "id-${local.prefix}-publisher"
  location            = var.location
  resource_group_name = azurerm_resource_group.hub.name
  tags                = local.tags
}

resource "azurerm_federated_identity_credential" "main" {
  count                     = var.enable_github_publisher ? 1 : 0
  name                      = "github-main"
  user_assigned_identity_id = azurerm_user_assigned_identity.publisher[0].id
  issuer                    = "https://token.actions.githubusercontent.com"
  audience                  = ["api://AzureADTokenExchange"]
  # GitHub's immutable subject for this repository, without a job environment.
  subject = "repo:barrosgusta@59765082/manufacturing-release-hub-dotnet@1501464936:ref:refs/heads/main"
}

resource "azurerm_role_assignment" "push" {
  count                = var.enable_github_publisher ? 1 : 0
  principal_id         = azurerm_user_assigned_identity.publisher[0].principal_id
  principal_type       = "ServicePrincipal"
  role_definition_name = "AcrPush"
  scope                = azurerm_container_registry.hub.id
}

output "github_publisher" {
  description = "Non-secret values for the release workflow when federation is provisioned."
  value = var.enable_github_publisher ? {
    client_id = azurerm_user_assigned_identity.publisher[0].client_id
    registry  = azurerm_container_registry.hub.name
  } : null
}
