# Source of these fixtures

Copied from minnex.core `contracts/fixtures/node/` (minnex.core main, commit 1e905c69). `index.json` names the schema of each file in `openapi/node.v1.yaml`. Copy them again when the contract changes, and generate `src/Minnex.Node.Client/Generated/NodeApi.g.cs` again from the same contract.

`job-food-failed.json` is of this repository: a failed job as the host answers it, with the error body of the contract in `error`. The other files hold no failed job.
