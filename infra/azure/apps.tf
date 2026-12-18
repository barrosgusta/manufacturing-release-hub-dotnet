locals {
  portal_host = "${local.prefix}-portal.${azurerm_container_app_environment.hub.default_domain}"
  erp_url     = "https://${local.prefix}-mock-erp.internal.${azurerm_container_app_environment.hub.default_domain}/"

  apps = var.runtime == null ? {} : {
    portal = {
      digest = var.runtime.portal_digest
      env = tomap({
        Authentication__Mode      = "Entra"
        Entra__TenantId           = var.tenant_id
        Entra__PortalClientId     = var.runtime.portal_client_id
        Entra__ApiClientId        = var.runtime.api_client_id
        Database__ApplyMigrations = "false"
        Ingress__TrustedSubnet    = local.apps_subnet
        AllowedHosts              = local.portal_host
        Erp__Url                  = local.erp_url
      })
    }
    worker = {
      digest = var.runtime.worker_digest
      env = tomap({
        Erp__Url                    = local.erp_url
        RELEASE_HUB_HEALTH_PORT     = "8080"
        RELEASE_HUB_HEALTH_BIND_ALL = "true"
      })
    }
    mock-erp = {
      digest = var.runtime.mock_erp_digest
      env = tomap({
        Erp__FailFirstAck = "false"
      })
    }
  }
}

resource "azurerm_container_app" "hub" {
  for_each                     = local.apps
  name                         = "${local.prefix}-${each.key}"
  resource_group_name          = azurerm_resource_group.hub.name
  container_app_environment_id = azurerm_container_app_environment.hub.id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"
  tags                         = local.tags

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.workload[each.key].id]
  }
  registry {
    server   = azurerm_container_registry.hub.login_server
    identity = azurerm_user_assigned_identity.workload[each.key].id
  }
  dynamic "secret" {
    for_each = toset(values(local.secrets[each.key]))
    content {
      name                = secret.value
      identity            = azurerm_user_assigned_identity.workload[each.key].id
      key_vault_secret_id = "${trimsuffix(azurerm_key_vault.hub.vault_uri, "/")}/secrets/${secret.value}"
    }
  }

  # Portal is reachable through the environment's private load balancer.
  # The ERP stays inside the environment. The worker has no ingress.
  dynamic "ingress" {
    for_each = each.key == "worker" ? [] : [each.key]
    content {
      external_enabled           = each.key == "portal"
      allow_insecure_connections = false
      target_port                = 8080
      transport                  = "auto"
      traffic_weight {
        latest_revision = true
        percentage      = 100
      }
    }
  }

  template {
    # A polling worker cannot wake from zero. The sandbox keeps one Blazor replica.
    min_replicas = 1
    max_replicas = 1
    container {
      name   = each.key
      image  = "${azurerm_container_registry.hub.login_server}/${each.key}@${each.value.digest}"
      cpu    = 0.5
      memory = "1Gi"

      dynamic "env" {
        for_each = merge({ DOTNET_ENVIRONMENT = "Production" }, each.value.env)
        content {
          name  = env.key
          value = env.value
        }
      }
      dynamic "env" {
        for_each = local.secrets[each.key]
        content {
          name        = env.key
          secret_name = env.value
        }
      }
      liveness_probe {
        dynamic "header" {
          for_each = each.key == "portal" ? [local.portal_host] : []
          content {
            name  = "Host"
            value = header.value
          }
        }
        transport        = "HTTP"
        port             = 8080
        path             = "/alive"
        initial_delay    = 15
        interval_seconds = 10
        timeout          = 3
      }
      readiness_probe {
        dynamic "header" {
          for_each = each.key == "portal" ? [local.portal_host] : []
          content {
            name  = "Host"
            value = header.value
          }
        }
        transport        = "HTTP"
        port             = 8080
        path             = "/health"
        interval_seconds = 10
        timeout          = 3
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
