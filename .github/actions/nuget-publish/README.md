# Roll out NuGet trusted publishing

Keep the consumer's existing `.github/workflows/build.yml`. It calls the shared
build workflow and then runs the publishing action in a job the consumer owns.
Do not pass a login output to another job or reusable workflow. The composite
validates the same-run artifact, exchanges OIDC, and pushes in one job.
Trusted release mirrors run only after validation and the NuGet.org push.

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
      new-test-runner: true
      minimum-major-minor: '8.0'
      stage-nuget-packages: ${{ vars.PARSERS_NUGET_TRUSTED_PUBLISHING == 'true' }}
    secrets:
      FEEDZ_KEY: ${{ secrets.FEEDZ_KEY }}
      NUGET_KEY: ${{ !(vars.PARSERS_NUGET_TRUSTED_PUBLISHING == 'true' && github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')) && secrets.NUGET_KEY || '' }}
  publish:
    needs: build
    if: vars.PARSERS_NUGET_TRUSTED_PUBLISHING == 'true' && github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')
    runs-on: ubuntu-latest
    environment: nuget-release
    permissions:
      id-token: write
      packages: write # Omit when the GitHub Packages mirror is not requested
    steps:
      - uses: actions/setup-dotnet@v5
        with:
          dotnet-version: 10.0.x
      - uses: FoundatioFx/Foundatio/.github/actions/nuget-publish@main
        with:
          user: ${{ vars.NUGET_USER }}
          artifact-id: ${{ needs.build.outputs.nuget-artifact-id }}
          package-ids: Foundatio.Parsers.ElasticQueries Foundatio.Parsers.LuceneQueries Foundatio.Parsers.SqlQueries
          mirror-org: foundatiofx
          feedz-feed: ${{ secrets.FEEDZ_KEY != '' && 'foundatio/foundatio' || '' }}
          feedz-key: ${{ secrets.FEEDZ_KEY }}
```

1. Land only the shared infrastructure first. Foundatio's own workflow and
   other non-opted-in callers keep their existing API-key behavior. Do not turn
   on trusted publishing until both shared pieces are available on `main`.
2. Protect Foundatio `main` with release-owner review and a required package
   handoff check. Both external references intentionally track `@main`, so
   either shared file can change between build and publish. Keep the
   `nuget-artifact-id` output and the artifact contents backward compatible
   across updates.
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
   back to an API key on error, and a trusted tag build must not receive
   `NUGET_KEY`. Non-opted-in builds and untagged CI retain the legacy behavior.
   Enable mirror permissions and inputs only for feeds that the caller uses.

## Reruns

- Rerun **all jobs** to rebuild. The build uploads under a new attempt-specific
  name and returns a fresh immutable artifact ID.
- Rerun **only failed publish jobs** to reuse the successful build’s original
  artifact ID. Never derive it from the publish attempt number. If the original
  artifact expired (seven days) or was deleted, rerun all jobs instead.
- A feed can fail after another feed accepted a package. After checking the
  existing versions, retry the publish job with the same artifact. Duplicate
  responses let retries proceed; they do not prove a fresh package was published.

See [GitHub rerun behavior](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/re-run-workflows-and-jobs)
and [downloading artifacts by ID](https://github.com/actions/download-artifact#download-artifacts-by-id).

See [GitHub environment protections](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments)
and [NuGet trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing).
