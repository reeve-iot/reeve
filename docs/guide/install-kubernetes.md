# Install on Kubernetes

If you already run a cluster at home, Reeve fits right in. On a single machine, [Docker](install-docker.md) is the
shorter way, and you get the same Reeve.

You need Kubernetes 1.30 or newer with a default StorageClass (somewhere to keep the database), and Helm 3.8 or newer.

## 1. Install Reeve

```bash
BASE=https://raw.githubusercontent.com/reeve-iot/reeve/v1.7.0/deploy/helm/quickstart

kubectl create namespace reeve
kubectl -n reeve create secret generic reeve-secrets \
  --from-literal=database-password="$(openssl rand -hex 32)" \
  --from-literal=jwt-signing-key="$(openssl rand -hex 64)" \
  --from-literal=oidc-state-signing-key="$(openssl rand -hex 48)" \
  --from-literal=bootstrap-admin-password="$(openssl rand -hex 16)"
kubectl -n reeve apply -f $BASE/database.yaml
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.7.0 \
  --namespace reeve -f $BASE/values.yaml
```

This generates the passwords, starts the database and then Reeve. Everything is in the namespace `reeve`.

## 2. Read the password and open the panel

```bash
kubectl -n reeve rollout status deployment/reeve-backend
kubectl -n reeve get secret reeve-secrets -o jsonpath='{.data.bootstrap-admin-password}' | base64 -d; echo
kubectl -n reeve port-forward service/reeve-frontend 5173:80
```

The first command waits until Reeve is ready, the second prints the password of the user `admin`, and the third makes the
panel available at <http://localhost:5173> for as long as it runs.

## 3. Make it yours

You can start using Reeve now. Set up the backup soon, and add the rest when you feel like it:

- **A real address.** Add an Ingress with your domain and certificate:
  [Ingress](../operations/deployment.md#ingress) in the technical docs.
- **A backup, and a database that survives a broken machine.** The quick installation runs one copy of the database, so
  [set up a backup](backup.md#on-kubernetes) before you rely on it. For a second copy that takes over, use
  [CloudNativePG](../operations/deployment.md#postgresql-with-a-standby-cloudnativepg).
- **Several copies of Reeve.** See [run Reeve on several machines](several-machines.md).
- **GitOps.** There is an [example for Argo CD](../operations/deployment.md#argo-cd).

## Next

- [First steps](first-steps.md): turn plugins on and add your first device
- [Chart settings](../operations/helm-values.md), in the technical docs
