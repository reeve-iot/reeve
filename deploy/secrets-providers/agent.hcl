vault {
  address = "https://openbao.example.invalid:8200"
  ca_cert = "/run/secrets/vault-ca.pem"
}
auto_auth {
  method "approle" {
    mount_path = "auth/approle"
    config = {
      role_id_file_path = "/run/secrets/vault_approle_role_id"
      secret_id_file_path = "/run/secrets/vault_approle_secret_id"
      remove_secret_id_file_after_reading = false
    }
  }
}
template {
  source      = "/etc/openbao/postgres-password.ctmpl"
  destination = "/run/reeve-secrets/postgres-password"
  perms       = "0444"
}
template {
  source      = "/etc/openbao/orleans-password.ctmpl"
  destination = "/run/reeve-secrets/orleans-password"
  perms       = "0444"
}
