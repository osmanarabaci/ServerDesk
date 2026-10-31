# Kubernetes test cluster (F4)

A single-node [kind](https://kind.sigs.k8s.io) cluster for the Kubernetes tests. It adds the context
`kind-serverdesk-test` to `~/.kube/config`.

```sh
brew install kind                                   # once
kind create cluster --config tests/docker/kind/cluster.yaml
kind load docker-image alpine:3.22 --name serverdesk-test
kubectl --context kind-serverdesk-test apply -f tests/docker/kind/workloads.yaml
kind delete cluster --name serverdesk-test          # remove everything again
```

Tests skip when the context is missing.
