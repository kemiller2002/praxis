namespace Praxis.Tests

open System
open System.IO
open System.Text.Json.Nodes
open Praxis.Domain.Work

/// Negative controls on the completion gate: evidence whose own content
/// contradicts the completion claim, and a completion declared by editing
/// state instead of transitioning, must not pass.
[<RequireQualifiedAccess>]
module CompletionGateNegativeControlTests =
    let private work root (arguments: string list) = CliHarness.ros root ("work" :: arguments)

    let private withRepository test =
        CliGolden.withRepository "ros-completion-gate" "Completion Gate Negative Controls" CliGolden.noPreparation true test

    let private trx (outcomes: string list) (finish: string) =
        let results =
            outcomes
            |> List.mapi (fun index outcome ->
                $"""    <UnitTestResult executionId="00000000-0000-0000-0000-00000000000{index}" testId="10000000-0000-0000-0000-00000000000{index}" testName="Tests.case{index}" outcome="{outcome}" />""")
            |> String.concat "\n"

        let passed = outcomes |> List.filter ((=) "Passed") |> List.length
        let failed = outcomes |> List.filter ((=) "Failed") |> List.length

        $"""<?xml version="1.0" encoding="utf-8"?>
<TestRun id="00000000-0000-0000-0000-000000000000" name="negative control" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Times creation="{finish}" queuing="{finish}" start="{finish}" finish="{finish}" />
  <Results>
{results}
  </Results>
  <ResultSummary outcome="{(if failed > 0 then "Failed" else "Completed")}">
    <Counters total="{outcomes.Length}" executed="{outcomes.Length}" passed="{passed}" failed="{failed}" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
  </ResultSummary>
</TestRun>
"""

    let private junitWithFailure =
        """<?xml version="1.0" encoding="UTF-8"?>
<testsuites>
  <testsuite name="suite" tests="2" failures="1" errors="0" skipped="0">
    <testcase classname="Suite" name="passes" />
    <testcase classname="Suite" name="fails"><failure message="expected 4 but was 5" /></testcase>
  </testsuite>
</testsuites>
"""

    let private started = "2026-09-09T18:00:00.000Z"
    let private completed = "2026-09-09T18:05:00.000Z"
    let private afterStart = "2026-09-09T18:03:00.0000000+00:00"
    let private beforeStart = "2026-09-09T17:00:00.0000000+00:00"

    let private completeWith root id (testsPath: string) =
        work root [ "start"; "--id"; id; "--occurred-at"; started; "--type"; "task" ] |> ignore
        CliHarness.write root "IMPLEMENTATION-NOTES.md" "Implemented.\n"

        work
            root
            [ "complete"; "--id"; id; "--occurred-at"; completed
              "--evidence"; "implementation=IMPLEMENTATION-NOTES.md"; "--evidence"; $"tests={testsPath}" ]

    let private refused root id (fragment: string) (result: CliHarness.Run) =
        CliGolden.expectExit 1 result
        CliGolden.contains fragment result.Err
        Assert.equal (Some "active") (CliGolden.text (CliGolden.contextItem root id) "semanticState")

    let private report format executed passed failed finished =
        TestReportReading.Report
            { Format = format
              Executed = executed
              Passed = passed
              Failed = failed
              FinishedAt = finished }

    let private domain =
        [ { Name = "completion gate: a test report that records failures, or no passing test, refutes tests evidence"
            Run =
              fun () ->
                  Assert.isTrue ((TestReportEvidence.refutation None (report "TRX" 2 1 1 None)).IsSome) "a failing report must refute"
                  Assert.isTrue ((TestReportEvidence.refutation None (report "TRX" 0 0 0 None)).IsSome) "an empty report must refute"
                  Assert.equal None (TestReportEvidence.refutation None (report "TRX" 2 2 0 None))
                  Assert.equal None (TestReportEvidence.refutation None TestReportReading.NotAReport) }

          { Name = "completion gate: a passing report that finished before the work began is stale"
            Run =
              fun () ->
                  let start = DateTimeOffset.Parse "2026-09-09T18:00:00Z"
                  let stale = report "TRX" 2 2 0 (Some(start.AddMinutes -1.0))
                  let fresh = report "TRX" 2 2 0 (Some(start.AddMinutes 1.0))
                  Assert.isTrue ((TestReportEvidence.refutation (Some start) stale).IsSome) "a stale report must refute"
                  Assert.equal None (TestReportEvidence.refutation (Some start) fresh)
                  // Without a known start, freshness is not judged.
                  Assert.equal None (TestReportEvidence.refutation None stale) }

          { Name = "completion gate: a terminal context state with no matching event is a finding"
            Run =
              fun () ->
                  let items =
                      [ { WorkItemId = "WI-EDITED"; State = LiveWorkState.Complete }
                        { WorkItemId = "WI-DONE"; State = LiveWorkState.Complete }
                        { WorkItemId = "WI-DROPPED"; State = LiveWorkState.Abandoned }
                        { WorkItemId = "WI-OPEN"; State = LiveWorkState.Active } ]

                  let events =
                      Map.ofList
                          [ "WI-EDITED", set [ "work.started" ]
                            "WI-DONE", set [ "work.started"; "work.completed" ]
                            "WI-OPEN", set [ "work.started" ] ]

                  Assert.equal
                      [ ".ros/context/current.json#WI-EDITED"; ".ros/context/current.json#WI-DROPPED" ]
                      (CompletionHistoryValidation.findings items events |> List.map _.Path) } ]

    let private cli =
        [ { Name = "work complete: a TRX recording a failed test is refused as tests evidence"
            Run =
              fun () ->
                  withRepository (fun root ->
                      CliHarness.write root "reports/failed.trx" (trx [ "Passed"; "Failed" ] afterStart)

                      completeWith root "WI-FAILED-TRX" "reports/failed.trx"
                      |> refused root "WI-FAILED-TRX" "tests evidence 'reports/failed.trx' refuted: TRX test report records 1 failed test(s)") }

          { Name = "work complete: a TRX whose run failed or aborted is refused even when no test is marked failed"
            Run =
              fun () ->
                  withRepository (fun root ->
                      let crashed (outcome: string) = (trx [ "Passed" ] afterStart).Replace("outcome=\"Completed\"", $"outcome=\"{outcome}\"")

                      for outcome in [ "Failed"; "Aborted"; "Error"; "Timeout" ] do
                          CliHarness.write root $"reports/{outcome}.trx" (crashed outcome)

                          completeWith root $"WI-RUN-{outcome.ToUpperInvariant()}" $"reports/{outcome}.trx"
                          |> refused root $"WI-RUN-{outcome.ToUpperInvariant()}" $"TRX test report records that the run itself ended as '{outcome}'") }

          { Name = "work complete: a JUnit report recording a failure is refused as tests evidence"
            Run =
              fun () ->
                  withRepository (fun root ->
                      CliHarness.write root "reports/junit.xml" junitWithFailure

                      completeWith root "WI-FAILED-JUNIT" "reports/junit.xml"
                      |> refused root "WI-FAILED-JUNIT" "JUnit test report records 1 failed test(s)") }

          { Name = "work complete: a passing TRX that finished before the work began is refused as stale"
            Run =
              fun () ->
                  withRepository (fun root ->
                      CliHarness.write root "reports/stale.trx" (trx [ "Passed"; "Passed" ] beforeStart)

                      completeWith root "WI-STALE-TRX" "reports/stale.trx"
                      |> refused root "WI-STALE-TRX" "TRX test report is stale") }

          { Name = "work complete: a passing TRX produced during the work is accepted"
            Run =
              fun () ->
                  withRepository (fun root ->
                      CliHarness.write root "reports/passed.trx" (trx [ "Passed"; "Passed" ] afterStart)
                      completeWith root "WI-PASSED-TRX" "reports/passed.trx" |> CliGolden.expectExit 0
                      Assert.equal (Some "complete") (CliGolden.text (CliGolden.contextItem root "WI-PASSED-TRX") "semanticState")) }

          { Name = "work complete: non-report tests evidence keeps its attestation meaning"
            Run =
              fun () ->
                  withRepository (fun root ->
                      CliHarness.write root "TESTS-NOTES.md" "Covered by new tests.\n"
                      completeWith root "WI-NOTES" "TESTS-NOTES.md" |> CliGolden.expectExit 0) }

          { Name = "validate: a hand-edited complete state with no work.completed event fails validation"
            Run =
              fun () ->
                  withRepository (fun root ->
                      CliHarness.ros root [ "validate" ] |> CliGolden.expectExit 0

                      let path = Path.Combine(root, ".ros", "context", "current.json")
                      let context = JsonNode.Parse(File.ReadAllText path)

                      let forged =
                          JsonNode.Parse
                              """{ "id": "WI-FORGED", "type": "task", "state": "complete", "semanticState": "complete",
                                   "evidence": [ { "type": "implementation", "path": "README.md" }, { "type": "tests", "path": "README.md" } ],
                                   "updatedAt": "2026-09-09T18:05:00.000Z", "completedAt": "2026-09-09T18:05:00.000Z" }"""

                      (context.["workItems"] :?> JsonArray).Add forged
                      File.WriteAllText(path, context.ToJsonString())

                      let result = CliHarness.ros root [ "validate" ]
                      CliGolden.expectExit 1 result
                      CliGolden.contains "work item 'WI-FORGED' is 'complete' but the event log records no 'work.completed' event for it" result.Err) } ]

    let tests = domain @ cli
