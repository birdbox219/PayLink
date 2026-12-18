#!/usr/bin/env bash
# Redirect into a new private file before first startup. Never overwrite a running stack's keys.
set -euo pipefail
target=${1:-.env}
[[ "$target" == .env || "$target" == .env.staging ]] || exit 2
umask 077
set -o noclobber
{
  echo "PAYLINK_AUTH_ISSUER=paylink-local-$(openssl rand -hex 8)"
  echo "PAYLINK_AUTH_AUDIENCE=paylink-local-client"
  for key in POSTGRES_PASSWORD PAYLINK_API_PASSWORD RABBITMQ_PASSWORD PAYLINK_AUTH_SIGNING_KEY \
    TOPUPNET_SIGNING_SECRET ELECTROCO_V2_SIGNING_SECRET ELECTROCO_SETTLEMENT_SIGNING_KEY \
    AQUACO_SETTLEMENT_SIGNING_KEY TOPUPNET_SETTLEMENT_SIGNING_KEY NETCO_SETTLEMENT_SIGNING_KEY; do
    echo "$key=$(openssl rand -hex 32)"
  done
} > "$target"
