# Source of these fixtures

`Fixtures/user/` and `Fixtures/contacts/` are copied from minnex.core `contracts/fixtures/user/` and `contracts/fixtures/contacts/` (minnex.core main, commit 1e905c69), with one change: the photos.stays claim key `stay_9f8e7d6c` is `stay-belem-tower` here, as in minnex.user `scripts/proof/contract`, so that the secret scan of this repository does not read it as a key. Each `index.json` names the schema of each file in `openapi/user.v1.yaml`, `openapi/contacts.v1.yaml`, or `schemas/`. Copy them again when the contracts change, and generate `src/Minnex.User.Client/Generated/UserApi.g.cs` and `ContactsApi.g.cs` again from the same contracts:

```sh
node <minnex.core>/packages/user-client/scripts/generate.mjs --csharp src/Minnex.User.Client/Generated
```
