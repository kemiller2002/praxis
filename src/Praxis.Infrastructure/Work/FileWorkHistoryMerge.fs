namespace Praxis.Infrastructure.Work

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Praxis.Domain.Work
open Praxis.Application.Work
open Praxis.Infrastructure.Json
open Praxis.Infrastructure.Artifacts

/// What the backlog queue contributed to a native history merge.
/// `Regenerated` means `queue.json` merged cleanly and only `queue.md` was rebuilt.
type WorkBacklogMergeSummary =
    { Regenerated: bool
      BaseRows: int
      LeftRows: int
      RightRows: int
      MergedRows: int
      NextSeq: int }

type WorkHistoryMergeResult =
    { History: WorkHistorySnapshot
      Backlog: WorkBacklogMergeSummary option }

/// Offline Git merge repair. Git index stages, not model-supplied JSON, are authority.
[<RequireQualifiedAccess>]
module FileWorkHistoryMerge =
    let private paths = [ ".ros/context/current.json"; ".ros/events/events.jsonl" ]
    let private queuePaths = [ ".ros/work/queue.json"; ".ros/work/queue.md" ]
    let private limit = 8 * 1024 * 1024
    let private git root args =
        let start = ProcessStartInfo("git", WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
        args |> List.iter start.ArgumentList.Add
        use child = new Process(StartInfo = start)
        if not (child.Start()) then failwith "cannot start Git"
        let output = child.StandardOutput.ReadToEndAsync()
        let error = child.StandardError.ReadToEndAsync()
        if not (child.WaitForExit(10000)) then
            child.Kill(true)
            child.WaitForExit()
            failwith "Git history observation timed out"
        let text = output.GetAwaiter().GetResult()
        error.GetAwaiter().GetResult() |> ignore
        if child.ExitCode <> 0 then failwith "Git history observation failed"
        if text.Length > limit then failwith "Git history observation exceeds size bound"
        text

    let private normalized (node: JsonNode) = if isNull node then "null" else CanonicalJson.stabilize node |> CanonicalJson.serializeCompact

    /// An event's `occurredAt` as a sortable UTC instant ("" when absent or unreadable).
    let private chronology (normalizedEvent: string) =
        try
            match (JsonNode.Parse normalizedEvent)["occurredAt"] with
            | :? JsonValue as value when value.GetValueKind() = JsonValueKind.String ->
                DateTimeOffset.Parse(value.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
            | _ -> ""
        with _ -> ""

    let private snapshot (context: string) (events: string) =
        let node = JsonNode.Parse(context) :?> JsonObject
        if node["schemaVersion"].GetValue<string>() <> "1.0.0" || node["protocolVersion"].GetValue<string>() <> "1.0.0" then
            failwith "unsupported work context version"
        if String.IsNullOrWhiteSpace(node["repository"].GetValue<string>()) then failwith "missing repository identity"
        let time = DateTimeOffset.Parse(node["updatedAt"].GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        let items = node["workItems"] :?> JsonArray
        { Metadata = node |> Seq.filter (fun p -> p.Key <> "workItems" && p.Key <> "updatedAt") |> Seq.map (fun p -> p.Key, normalized p.Value) |> Map.ofSeq
          UpdatedAt = time
          Items = items |> Seq.map (fun item -> item["id"].GetValue<string>(), normalized item) |> Seq.toList
          Events = events.Split('\n') |> Array.filter (String.IsNullOrWhiteSpace >> not) |> Array.map (fun line ->
              let event = JsonNode.Parse line
              event["eventId"].GetValue<string>(), normalized event) |> Array.toList }

    let private render (contexts: string list) (merged: WorkHistorySnapshot) : WorkStateWrite list =
        let originals = contexts |> List.map (fun text -> JsonNode.Parse(text) :?> JsonObject)
        let node = originals.Head.DeepClone() :?> JsonObject
        for entry in node |> Seq.map _.Key |> Seq.toList do
            if entry <> "workItems" && entry <> "updatedAt" && not (merged.Metadata.ContainsKey entry) then node.Remove entry |> ignore
        for KeyValue(key, value) in merged.Metadata do
            node[key] <- originals |> List.tryPick (fun source ->
                if source.ContainsKey key && normalized source[key] = value then Some(if isNull source[key] then null else source[key].DeepClone()) else None)
                |> Option.defaultWith (fun () -> JsonNode.Parse value)
        node["updatedAt"] <- JsonValue.Create(merged.UpdatedAt.ToString("O"))
        let items = JsonArray()
        let originalItems = originals |> List.collect (fun source -> source["workItems"] :?> JsonArray |> Seq.toList)
        for id, item in merged.Items do
            let original = originalItems |> List.find (fun source -> source["id"].GetValue<string>() = id && normalized source = item)
            items.Add(original.DeepClone())
        node["workItems"] <- items
        // Reuse original event bytes below: normalized values are only comparison keys.
        [ { Path = paths[1]; Content = merged.Events |> List.map snd |> String.concat "\n" |> fun s -> s + "\n" }
          { Path = paths[0]; Content = node.ToJsonString(JsonSerializerOptions(WriteIndented = true)) + "\n" } ]

    let private backlogSnapshot (text: string) : WorkBacklogSnapshot =
        let node = JsonNode.Parse(text) :?> JsonObject
        if node["schemaVersion"].GetValue<string>() <> "1.0.0" then failwith "unsupported backlog queue version"
        let items = node["items"] :?> JsonArray |> Seq.map (fun item -> item :?> JsonObject) |> Seq.toList
        { Metadata = node |> Seq.filter (fun p -> p.Key <> "items" && p.Key <> "nextSeq") |> Seq.map (fun p -> p.Key, normalized p.Value) |> Map.ofSeq
          NextSeq = node["nextSeq"].GetValue<int>()
          Items = items |> List.map (fun item -> item["id"].GetValue<string>(), normalized item)
          Reidentified =
            items |> List.choose (fun item ->
                match item["reidentifiedFrom"] with
                | :? JsonValue as value when value.GetValueKind() = JsonValueKind.String -> Some(value.GetValue<string>())
                | _ -> None) |> Set.ofList }

    /// Rebuilds `queue.json` from original row nodes exactly as the backlog writer serializes it.
    let private renderQueue (queues: string list) (merged: WorkBacklogSnapshot) =
        let originals = queues |> List.map (fun text -> JsonNode.Parse(text) :?> JsonObject)
        let node = originals.Head.DeepClone() :?> JsonObject
        node["nextSeq"] <- JsonValue.Create merged.NextSeq
        let originalItems = originals |> List.collect (fun source -> source["items"] :?> JsonArray |> Seq.toList)
        let items = JsonArray()
        for id, item in merged.Items do
            let original = originalItems |> List.find (fun source -> source["id"].GetValue<string>() = id && normalized source = item)
            items.Add(original.DeepClone())
        node["items"] <- items
        node.ToJsonString FileBacklogQueueRepository.serializerOptions + "\n"

    /// `queue.md` is never merged as text: it is the backlog writer's own projection
    /// of the merged queue over the merged live context.
    let private renderQueueMarkdown (queue: string) (context: string) =
        let rows =
            (JsonNode.Parse(queue)["items"] :?> JsonArray)
            |> Seq.choose (function :? JsonObject as item -> FileBacklogQueueRepository.rowOf item | _ -> None)
            |> Seq.toList
        match Praxis.Contracts.Work.WorkContextPlanContract.parseJson context with
        | Error error -> failwith error
        | Ok view -> QueuePresentation.mergedRows rows view.WorkItems |> QueuePresentation.renderMarkdown

    /// A pending journal is accepted only when it is this exact merge's write set.
    let private pendingIsExact (file: string) (writes: (string * string) list) label =
        if File.Exists file then
            let journal = JsonNode.Parse(File.ReadAllText file)
            let exact = journal["writes"] :?> JsonArray |> Seq.map (fun w -> w["path"].GetValue<string>(), w["content"].GetValue<string>()) |> Seq.toList
            if exact = writes then Ok true else Error $"pending {label} transaction is not this exact history merge"
        else Ok false

    let private safeFile (root: string) (path: string) =
        let mutable current = root
        for segment in path.Split('/') do
            current <- Path.Combine(current, segment)
            if (File.Exists current || Directory.Exists current) && File.GetAttributes(current).HasFlag FileAttributes.ReparsePoint then
                failwith "history path contains a link"
        current

    let private statePaths = paths @ queuePaths

    /// A state path's index shape during the pending merge.
    type private PathShape =
        | Absent
        | Clean
        | Conflicted

    /// `path -> stage -> object id` from `git ls-files --stage`.
    let private indexStages (listing: string) =
        listing.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList
        |> List.map (fun line ->
            let fields = line.Split([| ' '; '\t' |])
            if fields.Length <> 4 || fields[0] <> "100644" then failwith $"Praxis state index entry is not a regular file: {line}"
            fields[3], (fields[2], fields[1]))
        |> List.groupBy fst
        |> List.map (fun (path, stages) -> path, stages |> List.map snd |> Map.ofList)
        |> Map.ofList

    let private shapeOf (stages: Map<string, Map<string, string>>) path =
        match Map.tryFind path stages |> Option.map (Map.keys >> Seq.sort >> Seq.toList) with
        | None -> Absent
        | Some [ "0" ] -> Clean
        | Some([ "1"; "2"; "3" ] | [ "2"; "3" ]) -> Conflicted
        | Some other -> failwith $"""unsupported Git conflict stages {String.Join(",", other)} for {path}"""

    /// A committed regular-file blob (object id, text), or None when the commit lacks the path.
    let private committed root (commit: string) path =
        let line = (git root [ "ls-tree"; commit; "--"; path ]).TrimEnd()
        if line = "" then None
        else
            let fields = line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
            if fields.Length <> 4 || fields[0] <> "100644" || fields[1] <> "blob" || fields[3] <> path then
                failwith $"committed {path} at {commit} is not a regular file"
            let size = Int64.Parse((git root [ "cat-file"; "-s"; fields[2] ]).Trim(), CultureInfo.InvariantCulture)
            if size > int64 limit then failwith $"{path} at {commit} exceeds the size bound"
            Some(fields[2], git root [ "cat-file"; "blob"; fields[2] ])

    /// One commit's native state texts. Git commits, not the mutable index, are authority.
    type private CommittedState =
        { Context: string
          Events: string
          Queue: string option }

    let private stateAt root commit =
        let text path = committed root commit path |> Option.map snd
        match text paths[0] with
        | None -> failwith $"commit {commit} has no {paths[0]}"
        | Some context -> { Context = context; Events = text paths[1] |> Option.defaultValue ""; Queue = text queuePaths[0] }

    let private snapshotsOf (state: CommittedState) = snapshot state.Context state.Events, state.Queue |> Option.map backlogSnapshot

    /// Three-way merge of whole native snapshots: history plus (optional) backlog queue.
    let private mergeSnapshots (baseline: WorkHistorySnapshot * WorkBacklogSnapshot option) (left: WorkHistorySnapshot * WorkBacklogSnapshot option) (right: WorkHistorySnapshot * WorkBacklogSnapshot option) =
        let emptyLike (queue: WorkBacklogSnapshot) = { queue with NextSeq = 0; Items = []; Reidentified = Set.empty }
        WorkHistoryMerge.planBy chronology (fst baseline) (fst left) (fst right)
        |> Result.bind (fun history ->
            match snd baseline, snd left, snd right with
            | None, None, None -> Ok None
            | Some b, Some l, Some r -> WorkBacklogMerge.plan b l r |> Result.map Some
            | None, Some l, Some r -> WorkBacklogMerge.plan (emptyLike l) l r |> Result.map Some
            | None, Some q, None
            | None, None, Some q -> Ok(Some q)
            | Some _, _, _ -> Error "backlog queue was removed on one side"
            |> Result.map (fun queue -> history, queue))

    /// The merge base's snapshots and, when it is a real single commit, that commit.
    /// A criss-cross history (two merge bases) gets a virtual base: the bases'
    /// own native merge, recursively, exactly as Git's recursive strategy does.
    let rec private baseSnapshots root depth (a: string) (b: string) =
        match (git root [ "merge-base"; "--all"; a; b ]).Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.toList with
        | [ single ] -> Ok(Some single, stateAt root single |> snapshotsOf)
        | [ x; y ] when depth < 8 ->
            baseSnapshots root (depth + 1) x y
            |> Result.bind (fun (_, virtualBase) -> mergeSnapshots virtualBase (stateAt root x |> snapshotsOf) (stateAt root y |> snapshotsOf))
            |> Result.mapError (fun error -> $"merge bases {x} and {y} (criss-cross history) do not merge: {error}")
            |> Result.map (fun merged -> None, merged)
        | [] -> Error "the merging commits share no merge base"
        | bases -> Error $"history merge supports at most two merge bases (found {bases.Length})"

    let merge root apply =
        try
            // Require exclusive, idle checkout: this lock serializes this command, not all native writers.
            match RegistryLock.acquire root "work-history-merge" RegistryLock.defaultSettings with
            | Error error -> Error error.Message
            | Ok lease ->
                try
                    let observeIndex () = git root ([ "ls-files"; "--stage"; "--" ] @ statePaths)
                    let observedIndex = observeIndex ()
                    let stages = indexStages observedIndex
                    let shape = shapeOf stages
                    // Any subset of the state paths may conflict: Git often merges one
                    // file cleanly (e.g. only one side appended events) while another conflicts.
                    let conflicted = statePaths |> List.filter (fun path -> shape path = Conflicted)
                    if conflicted.IsEmpty then failwith "no Praxis state path is conflicted; nothing to merge"
                    if paths |> List.exists (fun path -> shape path = Absent) then failwith "native history paths are missing from the index"
                    let mergeHead () =
                        try git root [ "rev-parse"; "--verify"; "-q"; "MERGE_HEAD" ] with _ -> failwith "no merge in progress (MERGE_HEAD is missing)"
                    let head () = git root [ "rev-parse"; "--verify"; "HEAD" ]
                    let observedMerge, observedHead = mergeHead (), head ()
                    let headCommit, mergeCommit = observedHead.Trim(), observedMerge.Trim()
                    let working () =
                        statePaths |> List.map (fun path -> let file = safeFile root path in if File.Exists file then Some(File.ReadAllText file) else None)
                    let targets = working ()
                    match baseSnapshots root 0 headCommit mergeCommit with
                    | Error error -> Error error
                    | Ok(baseCommit, baseState) ->
                        for path in statePaths do
                            if shape path = Absent && [ headCommit; mergeCommit ] |> List.exists (fun commit -> (committed root commit path).IsSome) then
                                failwith $"{path} is committed but missing from the index"
                        // The mutable index is not authority by itself: bind every conflict stage to its real commit.
                        for path in conflicted do
                            let pathStages = stages[path]
                            let bind stage commit =
                                if Map.tryFind stage pathStages <> (committed root commit path |> Option.map fst) then
                                    failwith $"{path} index stage {stage} does not match commit {commit}"
                            bind "2" headCommit
                            bind "3" mergeCommit
                            baseCommit |> Option.iter (bind "1")
                        // A path Git merged cleanly must be unedited: the working file equals its index entry.
                        for path, target in List.zip statePaths targets do
                            if shape path = Clean && target <> Some(git root [ "cat-file"; "blob"; stages[path]["0"] ]) then
                                failwith $"working {path} differs from its merged index entry"
                        let headState, mergeState = stateAt root headCommit, stateAt root mergeCommit
                        let headSnapshots, mergeSnapshotsOfSide = snapshotsOf headState, snapshotsOf mergeState
                        match mergeSnapshots baseState headSnapshots mergeSnapshotsOfSide with
                        | Error error -> Error error
                        | Ok(merged, mergedQueue) ->
                            let writes = render [ headState.Context; mergeState.Context ] merged
                            // Preserve byte-for-byte event lines, including original property ordering used for IDs.
                            let rawEvents = [ headState.Events; mergeState.Events ] |> List.collect (fun text -> text.Split('\n') |> Array.filter (String.IsNullOrWhiteSpace >> not) |> Array.toList)
                            let eventId (line: string) = (JsonNode.Parse line).["eventId"].GetValue<string>()
                            let eventById = rawEvents |> List.map (fun line -> eventId line, line) |> List.rev |> Map.ofList
                            let writes = { writes.Head with Content = merged.Events |> List.map (fst >> fun id -> eventById[id]) |> String.concat "\n" |> fun s -> s + "\n" } :: writes.Tail
                            let mergedContext = (writes |> List.find (fun w -> w.Path = paths[0])).Content
                            let rows (queue: WorkBacklogSnapshot option) = queue |> Option.map _.Items.Length |> Option.defaultValue 0
                            // The backlog participates only when one of its files conflicted.
                            let backlog =
                                if not (queuePaths |> List.exists (fun path -> List.contains path conflicted)) then None
                                else
                                    match mergedQueue with
                                    | None -> failwith "backlog queue conflicted but no side has queue.json"
                                    | Some queue ->
                                        let regenerated = shape queuePaths[0] = Clean
                                        // queue.json merged cleanly: keep its index bytes and only regenerate queue.md.
                                        let text =
                                            if regenerated then targets[2] |> Option.get
                                            else renderQueue ([ headState.Queue; mergeState.Queue ] |> List.choose id) queue
                                        let nextSeq = if regenerated then (backlogSnapshot text).NextSeq else queue.NextSeq
                                        let mergedRows = if regenerated then (backlogSnapshot text).Items.Length else queue.Items.Length
                                        Some({ Regenerated = regenerated; BaseRows = rows (snd baseState); LeftRows = rows (snd headSnapshots)
                                               RightRows = rows (snd mergeSnapshotsOfSide); MergedRows = mergedRows; NextSeq = nextSeq }, text)
                            let backlogWrites : BacklogStateWrite list =
                                match backlog with
                                | None -> []
                                | Some(_, queue) ->
                                    [ { Path = queuePaths[0]; Content = queue }
                                      { Path = queuePaths[1]; Content = renderQueueMarkdown queue mergedContext } ]
                            let result = { History = merged; Backlog = backlog |> Option.map fst }
                            if apply then
                                if observeIndex () <> observedIndex || mergeHead () <> observedMerge || head () <> observedHead || working () <> targets then
                                    failwith "Git or working history changed during observation"
                                // Check both journals before writing anything; a crash between the two
                                // transactions re-runs to the identical write sets and accepts what was applied.
                                match pendingIsExact (WorkStateTransaction.transactionPath root) (writes |> List.map (fun w -> w.Path, w.Content)) "history",
                                      (if backlogWrites.IsEmpty then Ok false
                                       else pendingIsExact (BacklogStateTransaction.transactionPath root) (backlogWrites |> List.map (fun w -> w.Path, w.Content)) "backlog") with
                                | Error error, _ | _, Error error -> Error error
                                | Ok historyPending, Ok backlogPending ->
                                    let historyPrepared = if historyPending then Ok() else WorkStateTransaction.prepare root writes |> Result.mapError _.Message
                                    historyPrepared
                                    |> Result.bind (fun () -> WorkStateTransaction.recover root |> Result.mapError _.Message)
                                    |> Result.bind (fun () ->
                                        if backlogWrites.IsEmpty then Ok()
                                        else
                                            let backlogPrepared = if backlogPending then Ok() else BacklogStateTransaction.prepare root backlogWrites |> Result.mapError _.Message
                                            backlogPrepared |> Result.bind (fun () -> BacklogStateTransaction.recover root |> Result.mapError _.Message))
                                    |> Result.map (fun () -> result)
                            else Ok result
                finally lease.Release() |> ignore
        with error -> Error $"native history merge refused: {error.Message}"

    /// History-only view kept for existing callers.
    let run root apply = merge root apply |> Result.map _.History
