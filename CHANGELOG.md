# Changelog

Every released version of the `Eolent.Invoicing*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (hub ADR 0004).

## Unreleased

### Added

- **The OpenAPI description as a golden file**, `openapi/invoicing.v1.json`: `OpenApiTests` serves the description of a host with Invoicing and Parties (the kernel's `MapEolentOpenApi`, which also checks the manifests' operations) and fails when it differs from the file. The whole Parties surface is in it on purpose, not only the company search the screens of Invoicing call: the file is exactly what an application with both modules serves, so it is generated, not hand-trimmed. The PATCH operations declare two request bodies, `application/merge-patch+json` (no field required) and `application/json` (every field required); they are different types, not interchangeable. The React implementation, eolent-invoicing-react, generates its types from it. After changing an endpoint run the tests with `EOLENT_UPDATE_OPENAPI=1` and commit the file. The description is the one `0.2.0-alpha.1` serves; no endpoint changed.

## 0.2.0-alpha.1 (the first release from this repository)

The Invoicing module leaves the kernel repository and becomes an add-on with a repository of its own (hub [ADR 0013](https://github.com/eolent/eolent/blob/main/docs/adr/0013-add-on-modules.md)). The package ids do not change: `0.1.0-alpha.1` was published from [eolent-dotnet](https://github.com/eolent/eolent-dotnet), with the kernel, and this is the next version. The history of the module's code came along (`git filter-repo`), so `git log` and `git blame` go back to its first commit. The module itself and its HTTP contract are unchanged since `0.1.0-alpha.1`.

**Upgrade from `0.1.0-alpha.1`:** this version needs the `0.2` kernel and Parties `0.2`. Move all three together, in one change: `EolentVersion`, `Eolent.Parties` and `Eolent.Invoicing` to `0.2.0-alpha.1` in `Directory.Packages.props`, then restore. There is no schema change.

### Changed

- **The manifest states the range of Parties it works with**: the dependency on `parties` in `module.json` has `versionRange` `>=0.2.0-alpha.1 <0.3.0`, so the kernel refuses at start an application whose Parties is outside it. CI checks that the Parties version the packages are built against is inside the range.

### Added

- The repository: CI (build, the module's tests, the architecture rules through the published `Eolent.Architecture` package, the data contract on a real PostgreSQL and SQL Server through the kernel's test packages, packages, licences, every PRD requirement has a test, the Parties range), the release workflow, and a nightly build against the kernel's `main` branch.
