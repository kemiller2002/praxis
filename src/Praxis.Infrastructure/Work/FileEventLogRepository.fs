namespace Praxis.Infrastructure.Work

open System.IO
open System.Text.Json

/// Reads the same `.ros/events/events.jsonl` file production's `workFindings`
/// reads for attribution: one JSON object per non-empty line, unioning each
/// event's `paths` array. Read-only: never writes the event log.
[<RequireQualifiedAccess>]
module FileEventLogRepository =
    let private eventPaths (line: string) =
        use document = JsonDocument.Parse line

        match document.RootElement.TryGetProperty "paths" with
        | true, value when value.ValueKind = JsonValueKind.Array ->
            value.EnumerateArray()
            |> Seq.choose (fun entry -> if entry.ValueKind = JsonValueKind.String then Some(entry.GetString()) else None)
            |> Seq.toList
        | _ -> []

    /// Every path named in any event's `paths` array, across the whole log.
    let readAttributedPaths (root: string) : Set<string> =
        let path = Path.Combine(root, ".ros", "events", "events.jsonl")

        if not (File.Exists path) then
            Set.empty
        else
            File.ReadAllLines path
            |> Array.filter (fun line -> line.Trim().Length > 0)
            |> Array.collect (eventPaths >> List.toArray)
            |> Set.ofArray

    let private eventWorkItem (line: string) =
        use document = JsonDocument.Parse line

        match document.RootElement.TryGetProperty "workItem" with
        | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
        | _ -> None

    /// Every work-item id any event in the log names, so an id that has left
    /// the queue and the live context is still known and never reallocated.
    let readWorkItemIds (root: string) : Set<string> =
        let path = Path.Combine(root, ".ros", "events", "events.jsonl")

        if not (File.Exists path) then
            Set.empty
        else
            File.ReadAllLines path
            |> Array.filter (fun line -> line.Trim().Length > 0)
            |> Array.choose eventWorkItem
            |> Set.ofArray

    /// A line that is not a JSON object naming a work item and a type
    /// contributes nothing (other contributors report malformed lines).
    let private eventTypeAndTime (line: string) =
        try
            use document = JsonDocument.Parse line

            let text (name: string) =
                if document.RootElement.ValueKind <> JsonValueKind.Object then
                    None
                else
                    match document.RootElement.TryGetProperty name with
                    | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
                    | _ -> None

            match text "workItem", text "type" with
            | Some workItem, Some eventType -> Some(workItem, (eventType, text "occurredAt" |> Option.defaultValue ""))
            | _ -> None
        with :? JsonException ->
            None

    /// Each work item's events as `(type, occurredAt)`, in log order.
    let readWorkItemEvents (root: string) : Map<string, (string * string) list> =
        let path = Path.Combine(root, ".ros", "events", "events.jsonl")

        if not (File.Exists path) then
            Map.empty
        else
            File.ReadAllLines path
            |> Array.filter (fun line -> line.Trim().Length > 0)
            |> Array.choose eventTypeAndTime
            |> Array.toList
            |> List.groupBy fst
            |> List.map (fun (workItem, events) -> workItem, events |> List.map snd)
            |> Map.ofList
