# No Azure credentials, real provider configuration or apply step.
mock_provider "azurerm" {
  override_during = plan

  mock_resource "azurerm_container_app_environment" {
    defaults = {
      id                = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.App/managedEnvironments/cae-mrh-fixture"
      default_domain    = "sandbox.eastus2.azurecontainerapps.io"
      static_ip_address = "10.42.0.20"
    }
  }
  mock_resource "azurerm_container_registry" {
    defaults = {
      id           = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.ContainerRegistry/registries/acrmrhfixture"
      login_server = "acrmrhfixture.azurecr.io"
    }
  }
  mock_resource "azurerm_key_vault" {
    defaults = {
      id        = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.KeyVault/vaults/kv-mrh-fixture"
      vault_uri = "https://kv-mrh-fixture.vault.azure.net/"
    }
  }
  mock_resource "azurerm_postgresql_flexible_server" {
    defaults = {
      id = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.DBforPostgreSQL/flexibleServers/pg-mrh-fixture"
    }
  }
}

override_resource {
  target          = azurerm_user_assigned_identity.workload["migrate"]
  override_during = plan
  values = {
    id           = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-mrh-fixture-migrate"
    principal_id = "99999999-9999-4999-8999-999999999990"
  }
}

override_resource {
  target          = azurerm_user_assigned_identity.workload["mock-erp"]
  override_during = plan
  values = {
    id           = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-mrh-fixture-mock-erp"
    principal_id = "99999999-9999-4999-8999-999999999991"
  }
}

override_resource {
  target          = azurerm_user_assigned_identity.workload["portal"]
  override_during = plan
  values = {
    id           = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-mrh-fixture-portal"
    principal_id = "99999999-9999-4999-8999-999999999992"
  }
}

override_resource {
  target          = azurerm_user_assigned_identity.workload["worker"]
  override_during = plan
  values = {
    id           = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-mrh-fixture-worker"
    principal_id = "99999999-9999-4999-8999-999999999993"
  }
}

variables {
  suffix                  = "fixture"
  location                = "eastus2"
  tenant_id               = "11111111-1111-4111-8111-111111111111"
  postgres_admin_password = "Synthetic-Only!123"
}

run "foundation" {
  command = plan

  assert {
    condition = (
      length(azurerm_user_assigned_identity.publisher) == 0 &&
      length(azurerm_federated_identity_credential.main) == 0 &&
      length(azurerm_role_assignment.push) == 0 && output.github_publisher == null
    )
    error_message = "The default sandbox must not trust GitHub or grant push access."
  }

  assert {
    condition     = length(azurerm_container_app.hub) == 0 && length(azurerm_container_app_job.migrate) == 0 && length(azurerm_role_assignment.read) == 0
    error_message = "Bootstrap must not start workloads or require pre-existing secrets."
  }
  assert {
    condition = (
      azurerm_container_app_environment.hub.internal_load_balancer_enabled &&
      azurerm_container_app_environment.hub.public_network_access == "Disabled" &&
      !azurerm_postgresql_flexible_server.hub.public_network_access_enabled &&
      !azurerm_container_registry.hub.public_network_access_enabled &&
      !azurerm_container_registry.hub.admin_enabled &&
      !azurerm_key_vault.hub.public_network_access_enabled &&
      azurerm_key_vault.hub.rbac_authorization_enabled
    )
    error_message = "The platform must be private and the registry admin account disabled."
  }
  assert {
    condition = (
      azurerm_postgresql_flexible_server.hub.version == "18" &&
      toset(keys(azurerm_postgresql_flexible_server_database.hub)) == toset(["release_hub", "mock_erp"]) &&
      toset(keys(azurerm_private_endpoint.services)) == toset(["vault", "registry"]) &&
      length(azurerm_private_dns_zone_virtual_network_link.hub) == 4 &&
      one(azurerm_private_dns_a_record.apps.records) == azurerm_container_app_environment.hub.static_ip_address
    )
    error_message = "Both databases and all four DNS paths must exist."
  }
}

run "github_publisher" {
  command = plan
  variables {
    enable_github_publisher = true
  }
  override_resource {
    target          = azurerm_user_assigned_identity.publisher[0]
    override_during = plan
    values = {
      id           = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg-mrh-fixture/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-mrh-fixture-publisher"
      principal_id = "99999999-9999-4999-8999-999999999994"
      client_id    = "88888888-8888-4888-8888-888888888888"
    }
  }
  assert {
    condition = (
      azurerm_federated_identity_credential.main[0].user_assigned_identity_id == azurerm_user_assigned_identity.publisher[0].id &&
      azurerm_federated_identity_credential.main[0].issuer == "https://token.actions.githubusercontent.com" &&
      one(azurerm_federated_identity_credential.main[0].audience) == "api://AzureADTokenExchange" &&
      azurerm_federated_identity_credential.main[0].subject == "repo:barrosgusta@59765082/manufacturing-release-hub-dotnet@1501464936:ref:refs/heads/main"
    )
    error_message = "Federate only this repository's main branch with Azure."
  }
  assert {
    condition = (
      azurerm_role_assignment.push[0].principal_id == azurerm_user_assigned_identity.publisher[0].principal_id &&
      azurerm_role_assignment.push[0].role_definition_name == "AcrPush" &&
      azurerm_role_assignment.push[0].scope == azurerm_container_registry.hub.id &&
      output.github_publisher.client_id == azurerm_user_assigned_identity.publisher[0].client_id &&
      output.github_publisher.registry == azurerm_container_registry.hub.name &&
      length(azurerm_role_assignment.read) == 0 && length(azurerm_container_app.hub) == 0 &&
      length(azurerm_container_app_job.migrate) == 0
    )
    error_message = "Image publishing must be independent of workloads, migrations and secret access."
  }
}

run "manual_migration" {
  command = plan
  variables {
    migration_digest = "sha256:${sha256("portal")}"
  }
  assert {
    condition = (
      length(azurerm_container_app.hub) == 0 &&
      length(azurerm_container_app_job.migrate[0].manual_trigger_config) == 1 &&
      azurerm_container_app_job.migrate[0].replica_retry_limit == 0 &&
      azurerm_container_app_job.migrate[0].template[0].container[0].args[0] == "--migrate" &&
      azurerm_container_app_job.migrate[0].template[0].container[0].image == "acrmrhfixture.azurecr.io/portal@${var.migration_digest}" &&
      keys(azurerm_role_assignment.read) == ["migrate/hub-migrator"] &&
      one(azurerm_container_app_job.migrate[0].secret).key_vault_secret_id == "https://kv-mrh-fixture.vault.azure.net/secrets/hub-migrator" &&
      one(azurerm_container_app_job.migrate[0].identity[0].identity_ids) == azurerm_user_assigned_identity.workload["migrate"].id
    )
    error_message = "The schema owner may only be used in the manual, single-shot migration job."
  }
}

run "private_runtime" {
  command = plan
  variables {
    migration_digest = "sha256:${sha256("portal")}"
    runtime = {
      portal_digest    = "sha256:${sha256("portal")}"
      worker_digest    = "sha256:${sha256("worker")}"
      mock_erp_digest  = "sha256:${sha256("mock-erp")}"
      portal_client_id = "22222222-2222-4222-8222-222222222222"
      api_client_id    = "33333333-3333-4333-8333-333333333333"
    }
  }
  assert {
    condition = (
      azurerm_container_app.hub["portal"].ingress[0].external_enabled &&
      !azurerm_container_app.hub["mock-erp"].ingress[0].external_enabled &&
      length(azurerm_container_app.hub["worker"].ingress) == 0 &&
      azurerm_container_app.hub["worker"].template[0].min_replicas == 1
    )
    error_message = "Only the portal belongs on the internal load balancer. The worker must poll without ingress."
  }
  assert {
    condition = alltrue([for key, app in azurerm_container_app.hub :
      app.template[0].container[0].image == "acrmrhfixture.azurecr.io/${key}@${local.apps[key].digest}" &&
      app.template[0].container[0].readiness_probe[0].path == "/health" &&
      app.template[0].container[0].liveness_probe[0].path == "/alive" &&
      alltrue([for edge in app.ingress : !edge.allow_insecure_connections])
    ])
    error_message = "Every app needs pinned images, both probes and TLS at ingress."
  }
  assert {
    condition = (
      toset(keys(azurerm_role_assignment.read)) == toset([
        "migrate/hub-migrator", "portal/hub-runtime", "portal/portal-client", "worker/hub-runtime", "mock-erp/erp-runtime"
      ]) &&
      alltrue([for grant in azurerm_role_assignment.pull : grant.role_definition_name == "AcrPull"]) &&
      alltrue([for key, grant in azurerm_role_assignment.read :
        grant.role_definition_name == "Key Vault Secrets User" &&
        grant.principal_id == azurerm_user_assigned_identity.workload[split("/", key)[0]].principal_id &&
        grant.scope == "${azurerm_key_vault.hub.id}/secrets/${split("/", key)[1]}"
      ])
    )
    error_message = "Runtime identities must have scoped read access only."
  }
  assert {
    condition = alltrue([for name, app in azurerm_container_app.hub :
      one(app.identity[0].identity_ids) == azurerm_user_assigned_identity.workload[name].id &&
      app.registry[0].identity == azurerm_user_assigned_identity.workload[name].id &&
      alltrue([for ref in app.secret :
        ref.identity == azurerm_user_assigned_identity.workload[name].id &&
        ref.key_vault_secret_id == "${azurerm_key_vault.hub.vault_uri}secrets/${ref.name}" &&
        ref.name != "hub-migrator"
      ])
    ])
    error_message = "Each application must use its own identity for both image pulls and vault references."
  }
  assert {
    condition = (
      local.apps.portal.env.Authentication__Mode == "Entra" &&
      local.apps.portal.env.Database__ApplyMigrations == "false" &&
      local.apps.portal.env.Ingress__TrustedSubnet == one(azurerm_subnet.apps.address_prefixes) &&
      local.apps.worker.env.RELEASE_HUB_HEALTH_BIND_ALL == "true" &&
      local.apps.worker.env.Erp__Url == local.apps.portal.env.Erp__Url &&
      local.apps.worker.env.Erp__Url == "https://mrh-fixture-mock-erp.internal.sandbox.eastus2.azurecontainerapps.io/" &&
      alltrue([for app in azurerm_container_app.hub :
        one([for item in app.template[0].container[0].env : item.value if item.name == "DOTNET_ENVIRONMENT"]) == "Production"
      ])
    )
    error_message = "Run the apps with Entra, private ERP routing and platform health checks. Keep migrations separate."
  }
}

run "reject_mutable_migration" {
  command = plan
  variables {
    migration_digest = "latest"
  }
  expect_failures = [var.migration_digest]
}

run "reject_invalid_names" {
  command = plan
  variables {
    suffix = "Bad Name!"
  }
  expect_failures = [var.suffix]
}

run "reject_runtime_without_migration" {
  command = plan
  variables {
    runtime = {
      portal_digest    = "sha256:${sha256("portal")}"
      worker_digest    = "sha256:${sha256("worker")}"
      mock_erp_digest  = "sha256:${sha256("mock-erp")}"
      portal_client_id = "22222222-2222-4222-8222-222222222222"
      api_client_id    = "33333333-3333-4333-8333-333333333333"
    }
  }
  expect_failures = [var.runtime]
}

run "reject_tagged_worker" {
  command = plan
  variables {
    migration_digest = "sha256:${sha256("portal")}"
    runtime = {
      portal_digest    = "sha256:${sha256("portal")}"
      worker_digest    = "latest"
      mock_erp_digest  = "sha256:${sha256("mock-erp")}"
      portal_client_id = "22222222-2222-4222-8222-222222222222"
      api_client_id    = "33333333-3333-4333-8333-333333333333"
    }
  }
  expect_failures = [var.runtime]
}

run "reject_shared_app_registration" {
  command = plan
  variables {
    migration_digest = "sha256:${sha256("portal")}"
    runtime = {
      portal_digest    = "sha256:${sha256("portal")}"
      worker_digest    = "sha256:${sha256("worker")}"
      mock_erp_digest  = "sha256:${sha256("mock-erp")}"
      portal_client_id = "22222222-2222-4222-8222-222222222222"
      api_client_id    = "22222222-2222-4222-8222-222222222222"
    }
  }
  expect_failures = [var.runtime]
}
