-- Environment the user assigned to a kubeconfig context (contexts are not inventory servers).
-- Contexts without a row use the name rule (prd/prod/production → Production).

CREATE TABLE kube_contexts (
    name        TEXT    NOT NULL PRIMARY KEY,
    environment INTEGER NOT NULL
);
