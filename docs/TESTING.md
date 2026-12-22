# Backend testing and quality signals

## Local verification

Fast tests:

    dotnet test AuditNode.Tests/AuditNode.Tests.csproj --filter "Category!=PostgreSQL&Category!=ApiIntegration"

PostgreSQL and API integration tests require a disposable PostgreSQL instance through AUDITNODE_TEST_POSTGRES. CI provides PostgreSQL with a Docker service container and fails when the required TRX evidence or coverage files are missing.

Contract tests carry `[Trait("Category", "Contract")]` and pin the serialized JSON of the responses the frontend reads. They also carry `ApiIntegration`, so the integration run executes them, and CI runs them a second time on their own:

    dotnet test AuditNode.API.IntegrationTests/AuditNode.API.IntegrationTests.csproj --filter "Category=Contract"

That second run writes `contract.trx` and goes through `scripts/Verify-Trx.ps1`, so a renamed, removed or retyped response field fails the job even when every C# consumer still compiles.

Coverage uses coverage.runsettings and emits OpenCover XML. Coverage is diagnostic evidence, not a percentage target. Test recommendations must still be based on behavior and risk.

## Sonar configuration

Sonar analysis is disabled by default. Enable it with these repository settings:

- Variable SONAR_ENABLED=true
- Variable SONAR_HOST_URL
- Variable SONAR_PROJECT_KEY
- Optional variable SONAR_ORGANIZATION for SonarCloud
- Secret SONAR_TOKEN

The workflow supports SonarQube Server and SonarCloud without selecting a provider in source control. When enabled, it downloads the exact coverage artifacts produced by the required test jobs, verifies that all three OpenCover reports exist, scans the Release build, and waits for the server-side quality gate.

Initial server-side policy:

- New blocker issues: zero
- New critical issues: zero
- Security hotspots: review required
- Coverage and duplication: report only until a stable baseline exists

Do not configure a 100 percent coverage gate or add tests only to increase the metric.

## Targeted mutation pilot

Phase 6 limits mutation analysis to `AuditNode.Infrastructure/Services/LabelAccessService.cs` and the focused `LabelAccessServiceTests` suite. It runs in the immutable Docker runner defined by `mutation/Dockerfile`; source is copied into the image and only reports are mounted back to the host.

The pilot uses Stryker.NET 4.16.0 with `break` set to zero. It is report-only, manual, and must not be treated as a repository-wide mutation score. A survived mutation justifies a new test only when it changes a real security or business outcome such as owner isolation, Mine/Shared separation, revoke/expiry, token exclusion, or Viewer/Editor capabilities.
