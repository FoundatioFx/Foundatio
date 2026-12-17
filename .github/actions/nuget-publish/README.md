# Roll out NuGet trusted publishing

Keep the consumer's existing `.github/workflows/build.yml`. It calls the shared
build workflow and then runs the publishing action in a job the consumer owns.
Do not pass a login output to another job or reusable workflow. The composite
validates the same-run artifact, exchanges OIDC, and pushes in one job.

This is the job shape for Foundatio.Parsers after the shared changes land on
Foundatio `main`. Keep the consumer's existing CI triggers and build inputs.

```yaml
jobs:
  build:
    permissions:
      contents: read
      packages: write # GitHub Packages mirror only
    uses: FoundatioFx/Foundatio/.github/workflows/build-workflow.yml@main
    with:
      solution: Foundatio.Parsers.slnx
      stage-nuget-packages: true
    secrets:
      FEEDZ_KEY: ${{ secrets.FEEDZ_KEY }}
  publish:
    needs: build
    if: github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')
    runs-on: ubuntu-latest
    environment: nuget-release
    permissions:
      id-token: write
    steps:
      - uses: FoundatioFx/Foundatio/.github/actions/nuget-publish@main
        with:
          user: ${{ vars.NUGET_USER }}
          package-ids: Foundatio.Parsers.ElasticQueries Foundatio.Parsers.LuceneQueries Foundatio.Parsers.SqlQueries
```

1. Land only the shared infrastructure first. Foundatio's own workflow and
   other non-opted-in callers keep their existing API-key behavior. Do not turn
   on trusted publishing until both shared pieces are available on `main`.
2. Protect Foundatio `main` with release-owner review and a required package
   handoff check. Both external references intentionally track `@main`, so
   either shared file can change between build and publish. Keep the
   `nuget-packages` artifact contract backward compatible across updates.
3. Before enabling a consumer, create `nuget-release` in GitHub with restricted
   version tags and required release reviewers; verify the protections are
   available and active. Referencing an unknown environment in YAML creates it
   without protections. Restrict version-tag creation and updates separately.
   Match the environment, repository and `build.yml` in the NuGet trusted
   publishing policy and scope it to the approved package IDs. Set `NUGET_USER`
   to the policy creator's NuGet profile name, not necessarily the package owner.
4. Pilot Parsers first. Test the exchange without a push using the same
   caller-owned workflow and protected environment; a test without the
   environment does not prove the release identity. Do not relax tag or
   reviewer protections to run the test. For the first approved release, inspect
   the package names/version and digests in the build summary before approving
   the publish job. The action checks the downloaded package metadata and
   digests before requesting a key. Verify the expected new versions on
   NuGet.org; a skipped duplicate is not evidence of a new release.
5. Migrate other consumers only after the pilot. A trusted job must never fall
   back to an API key on error, and an opted-in build must not receive
   `NUGET_KEY`. Keep package mirror permissions on the build job, not the
   NuGet publish job.

See [GitHub environment protections](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments)
and [NuGet trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing).
