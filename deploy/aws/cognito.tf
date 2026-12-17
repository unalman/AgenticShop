# Amazon Cognito: the identity provider. Users live here, not in any service database — no service
# stores a password or builds a login endpoint. Deliberately in this module (deploy/aws), NOT in
# platform: users survive when the platform is destroyed between sessions.

resource "aws_cognito_user_pool" "main" {
  name = "agenticshop"

  # Only administrators create users. There is no public sign-up; the EKS smoke test creates its
  # temporary user through the admin API and deletes it afterwards.
  admin_create_user_config {
    allow_admin_create_user_only = true
  }

  username_attributes      = ["email"]
  auto_verified_attributes = ["email"]

  password_policy {
    minimum_length    = 12
    require_lowercase = true
    require_uppercase = true
    require_numbers   = true
    require_symbols   = true
  }
}

resource "aws_cognito_user_pool_client" "main" {
  name         = "agenticshop"
  user_pool_id = aws_cognito_user_pool.main.id

  # No secret: the services validate tokens, they do not exchange codes as a confidential client.
  # A secret here would be one more value to distribute and rotate for no gain.
  generate_secret = false

  # SRP keeps the password out of the request; ADMIN_USER_PASSWORD_AUTH is what the smoke test
  # uses to sign its temporary user in. ALLOW_USER_PASSWORD_AUTH is deliberately absent — it
  # would let a client send the password directly, which SRP exists to avoid.
  explicit_auth_flows = [
    "ALLOW_USER_SRP_AUTH",
    "ALLOW_REFRESH_TOKEN_AUTH",
    "ALLOW_ADMIN_USER_PASSWORD_AUTH",
  ]
}

# Membership of this group is what the services' admin policy checks (the cognito:groups claim).
resource "aws_cognito_user_group" "admin" {
  name         = "admin"
  user_pool_id = aws_cognito_user_pool.main.id
  description  = "Administrators: the only callers allowed to write Catalog and Stock."
}

# No users in Terraform: their passwords would end up in the state file.
