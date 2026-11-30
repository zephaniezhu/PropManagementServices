#!/usr/bin/env bash
# One-time Google Cloud setup so GitHub Actions can push service images to Artifact Registry
# without a service-account key file (Workload Identity Federation).
#
# GitHub issues each workflow run a short-lived OIDC token; Google trusts tokens only from this
# repository's master branch and swaps them for 1-hour credentials of the github-ci service
# account, which can do one thing: write images to the proptrack repository.
#
# Usage: gcloud auth login, then  bash scripts/gcp/setup-image-registry.sh
# Safe to re-run: steps whose resource already exists are skipped.
set -euo pipefail

PROJECT_ID="proptrack-516206"
REGION="us-west2"
REPOSITORY="proptrack"
SERVICE_ACCOUNT="github-ci"
POOL="github"
PROVIDER="github-actions"
GITHUB_REPO="zephaniezhu/PropManagementServices"
# The numeric ID never changes; the name could be deleted and re-registered by someone else.
GITHUB_REPO_ID="1280759157"

SA_EMAIL="${SERVICE_ACCOUNT}@${PROJECT_ID}.iam.gserviceaccount.com"
exists() { "$@" >/dev/null 2>&1; }
# A just-created service account takes a few seconds to become visible to IAM, so a binding
# made right after creation can fail with "does not exist". Retry for up to a minute.
retry() {
  local attempt
  for attempt in 1 2 3 4 5 6; do
    "$@" >/dev/null && return 0
    echo "   not ready yet (attempt ${attempt}/6), retrying in 10s..."
    sleep 10
  done
  "$@"
}

gcloud config set project "$PROJECT_ID"
PROJECT_NUMBER="$(gcloud projects describe "$PROJECT_ID" --format='value(projectNumber)')"

echo "== Enable APIs"
gcloud services enable \
  artifactregistry.googleapis.com iam.googleapis.com \
  iamcredentials.googleapis.com sts.googleapis.com

echo "== Docker repository ${REPOSITORY} in ${REGION}"
exists gcloud artifacts repositories describe "$REPOSITORY" --location="$REGION" ||
  gcloud artifacts repositories create "$REPOSITORY" \
    --repository-format=docker --location="$REGION" \
    --description="PropTrack service images, tagged with the git commit SHA"

# Keep the 5 newest images per service and delete the rest (runs daily on Google's side).
gcloud artifacts repositories set-cleanup-policies "$REPOSITORY" --location="$REGION" \
  --policy="$(dirname "$0")/cleanup-policy.json" --no-dry-run

echo "== Service account ${SA_EMAIL}"
exists gcloud iam service-accounts describe "$SA_EMAIL" ||
  gcloud iam service-accounts create "$SERVICE_ACCOUNT" \
    --display-name="GitHub Actions image publisher"

# Write access to this one repository only, not project-wide.
retry gcloud artifacts repositories add-iam-policy-binding "$REPOSITORY" \
  --location="$REGION" --member="serviceAccount:${SA_EMAIL}" \
  --role="roles/artifactregistry.writer" --condition=None

echo "== Workload identity pool and GitHub provider"
exists gcloud iam workload-identity-pools describe "$POOL" --location=global ||
  gcloud iam workload-identity-pools create "$POOL" \
    --location=global --display-name="GitHub Actions"

exists gcloud iam workload-identity-pools providers describe "$PROVIDER" \
    --location=global --workload-identity-pool="$POOL" ||
  gcloud iam workload-identity-pools providers create-oidc "$PROVIDER" \
    --location=global --workload-identity-pool="$POOL" \
    --display-name="GitHub Actions OIDC" \
    --issuer-uri="https://token.actions.githubusercontent.com" \
    --attribute-mapping="google.subject=assertion.sub,attribute.repository_id=assertion.repository_id,attribute.ref=assertion.ref" \
    --attribute-condition="assertion.repository_id=='${GITHUB_REPO_ID}' && assertion.ref=='refs/heads/master'"

# Let identities from that repository act as the service account.
retry gcloud iam service-accounts add-iam-policy-binding "$SA_EMAIL" \
  --role="roles/iam.workloadIdentityUser" \
  --member="principalSet://iam.googleapis.com/projects/${PROJECT_NUMBER}/locations/global/workloadIdentityPools/${POOL}/attribute.repository_id/${GITHUB_REPO_ID}" \
  --condition=None

echo
echo "Done. Add this repository variable on GitHub (${GITHUB_REPO} → Settings → Secrets and variables → Actions → Variables):"
echo "  GCP_WORKLOAD_IDENTITY_PROVIDER = projects/${PROJECT_NUMBER}/locations/global/workloadIdentityPools/${POOL}/providers/${PROVIDER}"
