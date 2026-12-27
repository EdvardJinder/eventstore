# Release documentation checklist

Use this checklist when preparing a package release:

- [ ] Compare public XML documentation with the implementation, especially IDs,
      ordering, delivery guarantees, tenant behavior, and failure semantics.
- [ ] Verify the repository and package READMEs compile conceptually against the
      current public registration APIs.
- [ ] Confirm PostgreSQL and SQL Server setup still documents
      `UseEventStore()` and `ExistingDbContext<TDbContext>()` accurately.
- [ ] Document every persistence-model change, including columns, keys, indexes,
      backfills, and provider-specific migration considerations.
- [ ] Verify package-specific limitations stay in the owning provider package
      rather than leaking into provider-neutral Core documentation.
- [ ] Inspect packed artifacts for README and XML documentation files and verify
      dependency metadata with the package-consumer smoke tests.
- [ ] Record intentional public API changes in the compatibility baseline before
      publishing.
- [ ] Run `eng/Test-Compatibility.ps1 <package-directory>` to verify both
      the 1.0.1 consumer binary and its source against the release packages.

## NuGet publication

The manual `release-nuget.yml` workflow uses [NuGet Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing).
The policy for the NuGet user `EdvardJinder` must match the GitHub owner
`EdvardJinder`, repository `eventstore`, and workflow file `release-nuget.yml`.
Leave the environment field empty while the publish job has no GitHub environment.

The pack job validates the packages and builds the consumer. Only the publish
job can request a short-lived NuGet key. If sign-in fails, check the policy
and workflow identity. The workflow does not read a stored NuGet API key.
