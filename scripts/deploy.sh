#!/bin/bash
# The deployment script is deploy/deploy.sh (the entry point of the deploy/ directory that server
# releases ship); this keeps the documented scripts/deploy.sh command working from a checkout.
exec "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../deploy/deploy.sh" "$@"
