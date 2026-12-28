namespace Praxis.Contracts.Cli

open System.Text.Json
open Praxis.Contracts
open Praxis.Domain.Artifacts

[<RequireQualifiedAccess>]
module FindingContract =
    let repair finding =
        if finding.Message.Contains("registry is stale") then
            "Run './praxis registry build'."
        elif finding.Field = "work_reconciliation" then
            "Never edit or hand-write reconciliation events. Restore the event log from version control, then re-run './praxis work reconcile' with Git evidence."
        elif finding.Field = "implementation_language" then
            "Reimplement this behaviour in F#/.NET and delete the file, or record an approved DF- decision and a narrow ros.json implementationPolicy exception (DF-ROS-2026-A049)."
        elif finding.Field.StartsWith("implementationPolicy", System.StringComparison.Ordinal) then
            "Correct ros.json implementationPolicy: each exception needs an exact path (or directory ending in '/') and the accepted DF- decision approving it."
        elif finding.Field = Praxis.Domain.Work.BacklogQueueValidation.statusAgreementField then
            "If the backlog row is a different obligation that reused the ID, rename the row with './praxis work reidentify --id ID --new-id NEW-ID --reason TEXT --occurred-at TIMESTAMP'; otherwise bring both records to the same state with the work lifecycle commands. Never hand-edit .ros state."
        elif finding.Field = Praxis.Domain.Work.BacklogQueueValidation.queueItemsField && finding.Path = Praxis.Domain.Work.BacklogQueueValidation.queuePath then
            "Restore .ros/work/queue.json from version control ('git restore .ros/work/queue.json', or 'git checkout REVISION -- .ros/work/queue.json' for an earlier commit). Never hand-edit .ros state."
        elif finding.Field = "base_ref" then
            "Correct PRAXIS_BASE_REF, or fetch the commit it names: 'git fetch origin REVISION' (in CI, check out with fetch-depth: 0). A force-push leaves the previous commit on no branch: fetch it by its full ID, or set PRAXIS_BASE_REF to the merge base with the default branch."
        elif finding.Field = "work_items" then
            "Run './praxis work begin --id WORK-ID --occurred-at TIMESTAMP', perform the change, then complete it with configured evidence."
        elif finding.Message.Contains("provenance record") then
            "Inside the responsible work execution, run the './praxis provenance record' command named in the message."
        elif finding.Field.StartsWith("provenance", System.StringComparison.Ordinal) then
            "Correct the provenance block (or re-record it with './praxis provenance record'); never rewrite another contributor's entry."
        else
            "Correct the named file and field, then run './praxis validate' again."

    /// `validate --json`: `valid` reflects errors only; warnings (currently
    /// provenance warnings) are reported with `"severity":"warning"` and
    /// never fail validation. With no warnings the output is byte-identical
    /// to the error-only contract.
    let renderJsonWithWarnings findings warnings =
        JsonRendering.renderIndented (fun (writer: Utf8JsonWriter) ->
            writer.WriteStartObject()
            writer.WriteBoolean("valid", findings |> List.isEmpty)
            writer.WriteStartArray("findings")

            let write severity (finding: ArtifactFinding) =
                writer.WriteStartObject()
                writer.WriteString("severity", (severity: string))
                writer.WriteString("path", finding.Path)

                if finding.Field.Length = 0 then
                    writer.WriteNull("field")
                else
                    writer.WriteString("field", finding.Field)

                writer.WriteString("message", finding.Message)
                writer.WriteString("repair", repair finding)
                writer.WriteEndObject()

            for finding in findings do
                write "error" finding

            for warning in warnings do
                write "warning" warning

            writer.WriteEndArray()
            writer.WriteEndObject())

    let renderJson findings = renderJsonWithWarnings findings []
