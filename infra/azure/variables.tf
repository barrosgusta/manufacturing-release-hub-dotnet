variable "suffix" {
  description = "Unique lowercase letters and digits for the sandbox's globally named resources."
  type        = string
  nullable    = false
  validation {
    condition     = can(regex("^[a-z0-9]{5,12}$", var.suffix))
    error_message = "Use 5 to 12 lowercase letters or digits."
  }
}

variable "location" {
  description = "Azure region supporting the chosen compute and database SKUs."
  type        = string
  nullable    = false
}

variable "tenant_id" {
  description = "Entra tenant shared by the vault and both app registrations."
  type        = string
  nullable    = false
  validation {
    condition     = can(regex(local.guid, var.tenant_id)) && var.tenant_id != local.empty_guid
    error_message = "Supply a non-empty tenant GUID."
  }
}

variable "postgres_admin_password" {
  description = "Bootstrap credential, provided at runtime. Never use it in a workload."
  type        = string
  sensitive   = true
  ephemeral   = true
  nullable    = false
}

variable "postgres_password_version" {
  description = "Increment when the administrator credential is rotated."
  type        = number
  default     = 1
  nullable    = false
  validation {
    condition     = var.postgres_password_version >= 1 && floor(var.postgres_password_version) == var.postgres_password_version
    error_message = "The credential revision must be a positive integer."
  }
}

variable "migration_digest" {
  description = "Portal image SHA-256 for the manual migration job. Leave null during initial bootstrap."
  type        = string
  default     = null
  validation {
    condition     = var.migration_digest == null || can(regex(local.digest, var.migration_digest))
    error_message = "Use an immutable sha256 digest for the migration image."
  }
}

variable "runtime" {
  description = "Enable only after migrating. Keep the running images unchanged when staging the next migration."
  type = object({
    portal_digest    = string
    worker_digest    = string
    mock_erp_digest  = string
    portal_client_id = string
    api_client_id    = string
  })
  default = null

  validation {
    condition     = var.runtime == null || var.migration_digest != null
    error_message = "Configure the manual migration job before starting the runtime."
  }
  validation {
    condition = var.runtime == null ? true : alltrue([
      for image in [var.runtime.portal_digest, var.runtime.worker_digest, var.runtime.mock_erp_digest] :
      can(regex(local.digest, image))
    ])
    error_message = "Every runtime image must use a sha256 digest, never a tag."
  }
  validation {
    condition = var.runtime == null ? true : try(
      lower(var.runtime.portal_client_id) != lower(var.runtime.api_client_id) &&
      alltrue([for id in [var.runtime.portal_client_id, var.runtime.api_client_id] :
        can(regex(local.guid, id)) && id != local.empty_guid
      ]), false
    )
    error_message = "Use two distinct non-empty Entra app registration GUIDs."
  }
}

locals {
  guid       = "(?i)^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$"
  empty_guid = "00000000-0000-0000-0000-000000000000"
  digest     = "^sha256:[0-9a-f]{64}$"
  prefix     = "mrh-${var.suffix}"
  tags = {
    project     = "manufacturing-release-hub"
    environment = "sandbox"
    managed_by  = "terraform"
  }
}
