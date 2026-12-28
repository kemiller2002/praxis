namespace Praxis.Domain.Work

open System

/// What a `tests` completion-evidence file records when it is a machine
/// readable test report (a VSTest TRX or a JUnit XML document).
type TestReportSummary =
    { Format: string
      Executed: int
      Passed: int
      /// Failed, errored, timed-out and aborted tests together.
      Failed: int
      /// When the run finished, if the report records it with an offset.
      FinishedAt: DateTimeOffset option }

[<RequireQualifiedAccess>]
type TestReportReading =
    /// Any other file. It stays what `tests` evidence always was: an
    /// attestation that the evidence exists, not a proof of behaviour.
    | NotAReport
    | Report of TestReportSummary
    /// A report with no failed test whose run nevertheless failed, for example
    /// because the test host crashed before it reached the remaining tests.
    | FailedRun of format: string * outcome: string

/// Negative controls on completion evidence (completion-gate reliability):
/// a report that itself records failures or a failed run, records no passing
/// test, or finished before the work began cannot be offered as `tests` evidence.
[<RequireQualifiedAccess>]
module TestReportEvidence =
    let private instant (value: DateTimeOffset) = value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ")

    /// Why a reading refutes `tests` evidence, or `None` when it does not.
    /// `notBefore` is when the completing work began, when known.
    let refutation (notBefore: DateTimeOffset option) (reading: TestReportReading) : string option =
        match reading with
        | TestReportReading.NotAReport -> None
        | TestReportReading.FailedRun(format, outcome) ->
            Some $"{format} test report records that the run itself ended as '{outcome}'; not every test may have run, so it cannot verify completion"
        | TestReportReading.Report report when report.Failed > 0 ->
            Some $"{report.Format} test report records {report.Failed} failed test(s) of {report.Executed} executed; a failing report cannot verify completion"
        | TestReportReading.Report report when report.Passed = 0 ->
            Some $"{report.Format} test report records no passing test ({report.Executed} executed); it cannot verify completion"
        | TestReportReading.Report { Format = format; FinishedAt = Some finished } ->
            match notBefore with
            | Some started when finished < started ->
                Some $"{format} test report is stale: the run finished at {instant finished}, before the work item started at {instant started}"
            | _ -> None
        | TestReportReading.Report _ -> None

/// A live work item's recorded state as validation sees it.
type LiveStateFact =
    { WorkItemId: string
      State: LiveWorkState }

type CompletionHistoryFinding =
    { Path: string
      Field: string
      Message: string }

/// A terminal live state is a claim: `complete` and `abandoned` are reached
/// only through a transition that appends `work.completed` /
/// `work.abandoned` to the event log. A context item in a terminal state the
/// log never recorded was declared, not transitioned into (for example, a
/// hand-edited `.ros/context/current.json`).
[<RequireQualifiedAccess>]
module CompletionHistoryValidation =
    let private requiredEvent (state: LiveWorkState) =
        match state with
        | LiveWorkState.Complete -> Some("complete", "work.completed")
        | LiveWorkState.Abandoned -> Some("abandoned", "work.abandoned")
        | LiveWorkState.Ready
        | LiveWorkState.Active
        | LiveWorkState.Blocked -> None

    /// `eventTypes` maps each work item to the event types the log records for it.
    let findings (items: LiveStateFact list) (eventTypes: Map<string, Set<string>>) : CompletionHistoryFinding list =
        items
        |> List.choose (fun item ->
            match requiredEvent item.State with
            | Some(code, eventType) when not (eventTypes |> Map.tryFind item.WorkItemId |> Option.exists (Set.contains eventType)) ->
                Some
                    { Path = $".ros/context/current.json#{item.WorkItemId}"
                      Field = "semanticState"
                      Message = $"work item '{item.WorkItemId}' is '{code}' but the event log records no '{eventType}' event for it" }
            | _ -> None)
