namespace Praxis.Tests

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes

/// `status` and the unified `validate` through the real CLI, compared with
/// the goldens frozen from the former Node implementation (ported from the
/// retired tests/status- and validate-unified-fsharp-differential.test.mjs).
[<RequireQualifiedAccess>]
module StatusValidateCliTests =
    let private work root (arguments: string list) =
        CliHarness.ros root ("work" :: arguments) |> CliGolden.expectExit 0

    // ----------------------------------------------------------------- status

    let private statusGolden = CliGolden.golden "status"

    let private sha256 (path: string) =
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes path)).ToLowerInvariant()

    /// The retired status fixtures were installed by the legacy Node
    /// bootstrap (`ros-bootstrap init`), which recorded its state only in
    /// `.ros/installation.json` and wrote no `.echelon/ros.json`. That is what
    /// an existing consumer repository still looks like, so the fixture is
    /// reproduced from a real `praxis init`: the current manifest is removed and
    /// the legacy snapshot is written literally in the shape the bootstrap
    /// wrote (`installationManifest` in the retired lib/bootstrap.mjs).
    let private legacyInstallation root =
        File.Delete(Path.Combine(root, ".echelon", "ros.json"))

        let file (relative: string) =
            $"""    {{ "path": "{relative}", "sha256": "{sha256 (Path.Combine(root, relative))}", "managed": true, "disposition": "installed" }}"""

        let files = [ "AGENTS.md"; "BOOTSTRAP.md"; "ros.json" ] |> List.map file |> String.concat ",\n"

        CliHarness.write
            root
            ".ros/installation.json"
            ($"""{{
  "schema_version": "1.0.0",
  "package": "{CliGolden.releasePackage ()}",
  "package_version": "{CliGolden.releaseVersion ()}",
  "profile": "greenfield",
  "project": "Status Differential",
  "project_slug": "status-differential",
  "installed_on": "2026-09-28",
  "update_policy": "additive; collisions require explicit migration",
  "files": [
{files}
  ]
}}"""
             + "\n")

    let private withLegacyRepository test =
        CliGolden.withRepository "ros-status" "Status Differential" legacyInstallation false test

    let private status root (arguments: string list) =
        let result = CliHarness.ros root ("status" :: arguments)
        CliGolden.expectExit 0 result
        result

    /// The retired `normalize`: the additive `installation` block (asserted
    /// separately) removed and execution ids reduced to presence.
    let private normalized (record: JsonNode) =
        // `continuity` (DF-ROS-2026-A042) is additive like `installation`; its
        // behaviour is pinned by CheckpointCliTests, as main's golden did.
        let copy = CliGolden.without (set [ "installation"; "continuity"; "upstreamSync" ]) record

        for item in CliGolden.items copy.["workItems"] do
            let ids = item.["telemetryExecutionIds"]
            item.AsObject().Remove "telemetryExecutionIds" |> ignore
            item.["hasExecIds"] <- JsonValue.Create((CliGolden.items ids).Length > 0)

        copy

    let private assertCommonInstallation (installation: JsonNode) =
        Assert.isTrue (not (isNull installation)) "status must carry the installation block"
        Assert.equal 1 (installation.["schemaVersion"].GetValue<int>())
        Assert.equal (Some "ros") (CliGolden.text installation "tool")
        Assert.equal (Some(CliGolden.releasePackage ())) (CliGolden.text installation "package")
        // One authoritative version source: the CLI reports release.json's version.
        Assert.equal (Some(CliGolden.releaseVersion ())) (CliGolden.text installation "cliVersion")
        Assert.isTrue (not (installation.AsObject().ContainsKey "managedArtifacts")) "managedArtifacts only appears with --verbose"

    let private assertLegacyInstallation (installation: JsonNode) =
        assertCommonInstallation installation
        Assert.equal (Some "upgrade-required") (CliGolden.text installation "state")
        Assert.equal (Some "legacy") (CliGolden.text installation "installedVersion")
        Assert.equal (Some(CliGolden.releaseVersion ())) (CliGolden.text installation "upgradeAvailable")
        CliGolden.jsonEqual null installation.["configurationVersion"]
        CliGolden.jsonEqual null installation.["managedArtifactCount"]
        // A legacy install is a warning, never an error.
        Assert.equal true (installation.["verified"].GetValue<bool>())

    let private assertCurrentInstallation (installation: JsonNode) =
        assertCommonInstallation installation
        Assert.equal (Some "installed") (CliGolden.text installation "state")
        Assert.equal (Some(CliGolden.releaseVersion ())) (CliGolden.text installation "installedVersion")
        Assert.equal 1 (installation.["configurationVersion"].GetValue<int>())
        Assert.equal (Some "greenfield") (CliGolden.text installation "profile")
        Assert.equal true (installation.["verified"].GetValue<bool>())
        CliGolden.jsonEqual null installation.["upgradeAvailable"]
        Assert.isTrue (installation.["managedArtifactCount"].GetValue<int>() > 0) "managed artifacts must be counted"

    let private statusTests =
        [ { Name = "status: a clean legacy installation reports passed validation and the legacy installation block"
            Run =
              fun () ->
                  withLegacyRepository (fun root ->
                      let parsed = CliGolden.parse (status root []).Out
                      CliGolden.jsonEqual (statusGolden "test1") (normalized parsed)
                      assertLegacyInstallation parsed.["installation"]) }

          { Name = "status: --json is identical to status, and --verbose adds the managed artifact list"
            Run =
              fun () ->
                  withLegacyRepository (fun root ->
                      let plain = status root []
                      Assert.equal plain.Out (status root [ "--json" ]).Out

                      // Adopt the .echelon manifest so there is an artifact list to show.
                      CliHarness.ros root [ "upgrade" ] |> CliGolden.expectExit 0
                      let verbose = (CliGolden.parse (status root [ "--verbose" ]).Out).["installation"]
                      assertCurrentInstallation (CliGolden.parse (status root []).Out).["installation"]
                      let artifacts = CliGolden.items verbose.["managedArtifacts"]
                      Assert.equal (verbose.["managedArtifactCount"].GetValue<int>()) artifacts.Length

                      for artifact in artifacts do
                          let ownership = artifact.["ownership"].GetValue<string>()

                          Assert.isTrue
                              (List.contains ownership [ "tool-owned"; "generated"; "user-owned"; "shared" ])
                              $"unexpected ownership {ownership}"

                          Assert.isTrue
                              (RegularExpressions.Regex.IsMatch(artifact.["sha256"].GetValue<string>(), "^[0-9a-f]{64}$"))
                              "sha256 must be 64 lowercase hex digits") }

          { Name = "status: active and blocked work, telemetry counts and a real finding are reported"
            Run =
              fun () ->
                  withLegacyRepository (fun root ->
                      for id, title in [ "WI-READY", "Ready item"; "WI-ACTIVE", "Active item" ] do
                          work root [ "capture"; "--id"; id; "--title"; title; "--occurred-at"; CliGolden.at () ]
                          work root [ "backlog-transition"; "--id"; id; "--action"; "ready"; "--occurred-at"; CliGolden.at () ]
                          work root [ "start"; "--id"; id; "--occurred-at"; CliGolden.at () ]

                      work root [ "block"; "--id"; "WI-ACTIVE"; "--reason"; "waiting"; "--occurred-at"; CliGolden.at () ]

                      CliGolden.updateJson root CliGolden.queuePath (fun queue ->
                          queue.["items"].AsArray().Add(
                              CliGolden.parse
                                  """{ "id": "WI-BAD", "title": "bad", "status": "not-a-status", "tags": [], "priority": "medium", "attachments": [],
                                       "createdAt": "2026-01-01T00:00:00.000Z", "updatedAt": "2026-01-01T00:00:00.000Z", "createdBy": "unknown", "source": "manual" }"""
                          ))

                      let parsed = CliGolden.parse (status root []).Out
                      CliGolden.jsonEqual (statusGolden "test2") (normalized parsed)
                      assertLegacyInstallation parsed.["installation"]) } ]

    // --------------------------------------------------------------- validate

    let private validateGolden = CliGolden.golden "validate-unified"

    let private withValidateRepository test =
        CliGolden.withRepository "ros-validate-unified" "Validate Unified Differential" CliGolden.noPreparation true test

    let private validate root (arguments: string list) = CliHarness.ros root ("validate" :: arguments)

    let private validateJson root = CliGolden.parse (validate root [ "--json" ]).Out

    let private validateTests =
        [ { Name = "validate: a clean installation passes in both text and --json output"
            Run =
              fun () ->
                  withValidateRepository (fun root ->
                      let text = validate root []
                      CliGolden.expectExit 0 text
                      Assert.equal "validation passed\n" text.Out
                      CliGolden.jsonEqual (validateGolden "clean").["json"] (validateJson root)) }

          { Name = "validate: a backlog-queue finding and a disabled-telemetry finding are combined"
            Run =
              fun () ->
                  withValidateRepository (fun root ->
                      CliGolden.updateJson root CliGolden.queuePath (fun queue ->
                          queue.["items"].AsArray().Add(
                              CliGolden.parse
                                  """{ "id": "WI-BAD", "title": "bad", "status": "not-a-status", "tags": [], "priority": "medium", "attachments": [],
                                       "createdAt": "2026-01-01T00:00:00.000Z", "updatedAt": "2026-01-01T00:00:00.000Z", "createdBy": "unknown", "source": "manual" }"""
                          ))

                      CliGolden.updateJson root "ros.json" (fun config -> config.["telemetry"] <- CliGolden.parse """{ "enabled": false }""")
                      let json = validateJson root
                      CliGolden.jsonEqual (validateGolden "combined").["json"] json
                      Assert.equal 2 (CliGolden.items json.["findings"]).Length) }

          { Name = "validate: a stale registry is reported"
            Run =
              fun () ->
                  withValidateRepository (fun root ->
                      CliHarness.write root "registries/decisions.json" """{"broken":true}"""
                      CliGolden.jsonEqual (validateGolden "stale").["json"] (validateJson root)) }

          { Name = "validate: artifact parse findings and a work-attribution finding render identically as JSON and text"
            Run =
              fun () ->
                  withValidateRepository (fun root ->
                      CliHarness.write
                          root
                          "research/decisions/DF-BROKEN--test.md"
                          "---\nid: not valid!!\ntitle: Broken\nstatus: accepted\n---\nBody.\n"

                      let expected = validateGolden "artifactAndAttribution"
                      CliGolden.jsonEqual expected.["json"] (validateJson root)
                      let text = validate root []
                      Assert.equal (expected.["textStatus"].GetValue<int>()) text.Exit
                      Assert.equal (expected.["textStdout"].GetValue<string>()) text.Out
                      Assert.equal (expected.["textStderr"].GetValue<string>()) text.Err) } ]

    // ------------------------------------------------------- base revision

    let private withInitialized test =
        let root = CliHarness.initializedRepository "praxis-validate" None

        try
            test root
        finally
            CliHarness.removeDirectory root

    let private validateAgainst root (baseRevision: string) (arguments: string list) =
        CliHarness.rosWith root [ "PRAXIS_BASE_REF", baseRevision ] arguments

    let private findingsNamed (path: string) (field: string) (result: CliHarness.Run) =
        CliGolden.items (CliGolden.parse result.Out).["findings"]
        |> List.filter (fun finding -> CliGolden.text finding "path" = Some path && CliGolden.text finding "field" = Some field)

    let private baseRevisionTests =
        [ { Name = "validate: a base revision that does not resolve is an error that says how to fix it"
            Run =
              fun () ->
                  withInitialized (fun root ->
                      CliGolden.expectExit 0 (validateAgainst root "HEAD" [ "validate" ])

                      // A typo, and the commit a force-push left behind.
                      for revision in [ "orgin/main"; "1234567890123456789012345678901234567890" ] do
                          let result = validateAgainst root revision [ "validate"; "--json" ]
                          CliGolden.expectExit 1 result
                          let finding = Assert.single (findingsNamed ".git" "base_ref" result)
                          CliGolden.contains revision (CliGolden.text finding "message" |> Option.defaultValue "")
                          CliGolden.contains "PRAXIS_BASE_REF" (CliGolden.text finding "repair" |> Option.defaultValue "")
                          CliGolden.contains "force-push" (CliGolden.text finding "repair" |> Option.defaultValue "")

                          let work = validateAgainst root revision [ "work"; "validate"; "--json" ]
                          CliGolden.expectExit 1 work
                          Assert.single (findingsNamed ".git" "base_ref" work) |> ignore) }

          { Name = "validate: the all-zero base revision of a new branch is accepted with a note"
            Run =
              fun () ->
                  withInitialized (fun root ->
                      let result = validateAgainst root (String('0', 40)) [ "validate" ]
                      CliGolden.expectExit 0 result
                      CliGolden.contains "NOTE" result.Err
                      CliGolden.contains "PRAXIS_BASE_REF is all zeros" result.Err) } ]

    // --------------------------------------------------------- queue shape

    let private queueShapeTests =
        [ { Name = "validate: a queue file without an items list is a finding, never a pass or a crash"
            Run =
              fun () ->
                  withInitialized (fun root ->
                      for content in
                          [ "{}"; """{"items":null}"""; """{"items":{}}"""; """{"items":"none"}"""; "[]"; "null"; "1"; ""; "{"
                            """{"items":[1]}"""; """{"items":[null]}"""; """{"items":[{"id":1}]}"""; """{"items":[{"id":"\ud800"}]}"""; """{"items":[],"items":{}}""" ] do
                          CliHarness.write root CliGolden.queuePath content

                          for result in
                              [ validateAgainst root "HEAD" [ "validate"; "--json" ]
                                CliHarness.ros root [ "work"; "backlog-validate"; "--json" ] ] do
                              CliGolden.expectExit 1 result
                              Assert.single (findingsNamed CliGolden.queuePath "items" result) |> ignore

                      CliHarness.write root CliGolden.queuePath """{"items":[]}"""
                      CliGolden.expectExit 0 (CliHarness.ros root [ "work"; "backlog-validate"; "--json" ])) }
          { Name = "add: a queue file that is not an object is refused, not a crash"
            Run =
              fun () ->
                  withInitialized (fun root ->
                      for content in [ "[]"; "null" ] do
                          CliHarness.write root CliGolden.queuePath content
                          let result = CliHarness.ros root [ "add"; "something" ]
                          Assert.isTrue (result.Exit = 1 || result.Exit = 2) $"expected a refusal, received exit {result.Exit}: {result.Err}"
                          CliGolden.contains "queue.json must contain a JSON object" result.Err
                          Assert.equal content (CliHarness.read root CliGolden.queuePath)) } ]

    let tests = statusTests @ validateTests @ baseRevisionTests @ queueShapeTests
