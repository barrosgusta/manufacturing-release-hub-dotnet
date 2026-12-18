# Leave computed fields unknown to catch resource counts or for_each keys that
# accidentally depend on an address, hostname or principal ID from Azure.
mock_provider "azurerm" {}

run "plan_before_azure_assigns_ids" {
  command = plan
  variables {
    suffix                  = "fixture"
    location                = "eastus2"
    tenant_id               = "11111111-1111-4111-8111-111111111111"
    postgres_admin_password = "Synthetic-Only!123"
    migration_digest        = "sha256:${sha256("portal")}"
    runtime = {
      portal_digest    = "sha256:${sha256("portal")}"
      worker_digest    = "sha256:${sha256("worker")}"
      mock_erp_digest  = "sha256:${sha256("mock-erp")}"
      portal_client_id = "22222222-2222-4222-8222-222222222222"
      api_client_id    = "33333333-3333-4333-8333-333333333333"
    }
  }

  assert {
    condition     = length(azurerm_container_app.hub) == 3 && length(azurerm_role_assignment.read) == 5
    error_message = "Workload and permission counts must be known on the first plan."
  }
}
