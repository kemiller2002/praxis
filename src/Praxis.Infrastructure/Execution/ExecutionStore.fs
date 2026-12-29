namespace Praxis.Infrastructure.Execution

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open Praxis.Contracts.Execution
open Praxis.Domain.Execution

/// Durable execution state under `.ros/executions/<execution-id>/`:
/// `envelope.json` is the materialized current envelope; `events.jsonl` is
/// the append-only ledger (step entries, transitions, scope resolutions).
/// A resumed execution is reconstructed from these files alone, never from
/// a conversation.
[<RequireQualifiedAccess>]
module ExecutionStore =
    let directory (root: string) = Path.Combine(root, ".ros", "executions")
    let private executionDir root (id: string) = Path.Combine(directory root, id)
    let private envelopePath root id = Path.Combine(executionDir root id, "envelope.json")
    let private eventsPath root id = Path.Combine(executionDir root id, "events.jsonl")

    /// A new execution identity: `EXE-<utc stamp>-<random>`. A competing
    /// attempt at the same work item always gets a new one (ORD-EXEC-074).
    let newId (now: DateTimeOffset) =
        let stamp = now.ToUniversalTime().ToString("yyyyMMdd'T'HHmmssfff'Z'")
        let suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes 4).ToLowerInvariant()
        $"EXE-{stamp}-{suffix}"

    let exists root id = File.Exists(envelopePath root id)

    let private writeAtomically (path: string) (text: string) =
        Directory.CreateDirectory(Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue ".") |> ignore
        let temp = path + $".{Guid.NewGuid():N}.tmp"
        File.WriteAllText(temp, text)
        File.Move(temp, path, true)

    let saveEnvelope root (envelope: ExecutionEnvelope) =
        writeAtomically (envelopePath root envelope.ExecutionId) ((ExecutionJson.envelope envelope).ToJsonString ExecutionJson.options + "\n")

    let loadEnvelope root id : Result<ExecutionEnvelope, string> =
        let path = envelopePath root id

        if not (File.Exists path) then
            Error $"execution {id} not found"
        else
            match JsonNode.Parse(File.ReadAllText path) with
            | null -> Error $"execution {id} envelope is empty"
            | node -> ExecutionJson.readEnvelope node

    let list root =
        let dir = directory root

        if Directory.Exists dir then
            Directory.GetDirectories dir |> Array.map Path.GetFileName |> Array.choose Option.ofObj |> Array.sort |> Array.toList
        else
            []

    /// Append one ledger line. Existing lines are never rewritten.
    let private appendLine root id (node: JsonNode) =
        let path = eventsPath root id
        Directory.CreateDirectory(Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue ".") |> ignore
        File.AppendAllText(path, node.ToJsonString ExecutionJson.compact + "\n")

    /// A step entry with who appended it and under which identities
    /// (PRX-EXEC-024).
    let appendEntry root id (entry: StepEntry) (attribution: EntryAttribution) =
        appendLine root id (ExecutionJson.attributedEntry entry attribution)

    let envelopeFile root id = envelopePath root id

    let appendRecord root id (kind: string) (fields: (string * string option) list) (at: DateTimeOffset) =
        let node = JsonObject()
        node["entry"] <- JsonValue.Create kind
        fields |> List.iter (fun (k, v) -> node[k] <- (v |> Option.map (fun s -> JsonValue.Create s :> JsonNode) |> Option.toObj))
        node["at"] <- JsonValue.Create(ExecutionJson.timestamp at)
        appendLine root id node

    let private lines root id =
        let path = eventsPath root id

        if File.Exists path then
            File.ReadAllLines path |> Array.filter (fun l -> l.Trim().Length > 0) |> Array.toList
        else
            []

    let private parseLine (line: string) = JsonNode.Parse line |> Option.ofObj

    let private kindOf (node: JsonNode) =
        match node["entry"] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, s -> s
            | _ -> ""
        | _ -> ""

    /// Step entries, in append order.
    let readEntries root id : Result<StepEntry list, string> =
        lines root id
        |> List.choose parseLine
        |> List.filter (fun n -> List.contains (kindOf n) [ "declared"; "started"; "observed"; "reconciled" ])
        |> List.fold (fun acc n -> acc |> Result.bind (fun xs -> ExecutionJson.readEntry n |> Result.map (fun e -> e :: xs))) (Ok [])
        |> Result.map List.rev

    /// Non-step records (transitions, scope resolutions, expansions).
    let readRecords root id kind =
        lines root id |> List.choose parseLine |> List.filter (fun n -> kindOf n = kind)

    let private field (name: string) (node: JsonNode) =
        match node[name] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, s -> Some s
            | _ -> None
        | _ -> None

    let resolvedResources root id =
        readRecords root id "scope-resolved" |> List.choose (field "resource") |> Set.ofList

    let recordField = field

    /// Every verdict in the ledger, in append order, a line at a time: a line
    /// that is not JSON, or a verdict that is not understood, says why.
    let private verdictLines root id =
        lines root id
        |> List.indexed
        |> List.choose (fun (index, line) ->
            try
                match parseLine line with
                | Some node when kindOf node = "verification" ->
                    match ExecutionJson.readLedgerVerdict node with
                    | Some verdict -> Some(Ok verdict)
                    | None -> Some(Error $"entry {index + 1} is a verification this Praxis does not understand")
                | _ -> None
            with
            | :? Text.Json.JsonException -> Some(Error $"line {index + 1} is not JSON")
            | :? InvalidOperationException -> Some(Error $"line {index + 1} is not a ledger entry"))

    let private readable (read: unit -> 'a) =
        try
            Ok(read ())
        with
        | :? IOException
        | :? UnauthorizedAccessException as ex -> Error ex.Message

    /// Every verdict in the ledger. One line that cannot be read makes the
    /// whole ledger unreadable: it may be the newest verdict.
    let readVerdicts root id : Result<LedgerVerdict list, string> =
        readable (fun () -> verdictLines root id)
        |> Result.bind (List.fold (fun acc line -> acc |> Result.bind (fun held -> line |> Result.map (fun v -> v :: held))) (Ok []))
        |> Result.map List.rev

    /// The next place in the repository's recorded order of verdicts, over
    /// every verdict that can be read, also in a damaged ledger. The caller
    /// holds the lifecycle lease, so no two verdicts of one checkout get the
    /// same place.
    let private nextVerdict root =
        let numbered =
            list root
            |> List.collect (fun id ->
                readable (fun () -> verdictLines root id) |> Result.defaultValue [] |> List.choose (Result.toOption >> Option.bind _.Sequence) |> List.map (fun order -> order, id))

        match numbered with
        | [] -> Ok 1L
        | _ ->
            match List.maxBy fst numbered with
            | Int64.MaxValue, id ->
                Error $"the ledger .ros/executions/{id}/events.jsonl already holds the highest possible sequence number, so no later verdict can be ordered after it; correct that entry, which Praxis did not write"
            | highest, _ -> Ok(highest + 1L)

    let appendVerification root id (record: VerificationRecord) =
        nextVerdict root |> Result.map (fun next -> appendLine root id (ExecutionJson.ledgerVerdict { Sequence = Some next; Record = record }))

    let readVerification root id =
        readRecords root id "verification" |> List.tryLast |> Option.bind ExecutionJson.readVerification

    /// Each attributed step entry's step and attribution, in append order.
    let attributions root id =
        lines root id
        |> List.choose parseLine
        |> List.filter (fun n -> List.contains (kindOf n) [ "declared"; "started"; "observed"; "reconciled" ])
        |> List.choose (fun n ->
            match field "step" n, Option.ofObj n["attribution"] |> Option.bind ExecutionJson.readAttribution with
            | Some step, Some a -> Some(step, a)
            | _ -> None)

/// Git adapter for workspace binding and boundary observation. A worktree is
/// an isolation *mechanism*, never a security sandbox (ORD-EXEC-032).
[<RequireQualifiedAccess>]
module GitWorkspace =
    let private output (cwd: string) (arguments: string list) =
        let info = ProcessStartInfo("git", arguments)
        info.WorkingDirectory <- cwd
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info.UseShellExecute <- false

        try
            use p = Process.Start info
            let out = p.StandardOutput.ReadToEnd()
            let err = p.StandardError.ReadToEnd()
            p.WaitForExit()
            if p.ExitCode = 0 then Ok out else Error(err.Trim())
        with ex ->
            Error ex.Message

    let private run cwd arguments = output cwd arguments |> Result.map _.Trim()

    /// Where Git keeps its own programs.
    let execPath cwd = run cwd [ "--exec-path" ]

    let head cwd = run cwd [ "rev-parse"; "HEAD" ]

    /// The checked-out branch; `None` for a detached HEAD or no repository.
    let branch cwd =
        match run cwd [ "rev-parse"; "--abbrev-ref"; "HEAD" ] with
        | Ok "HEAD"
        | Error _ -> None
        | Ok name -> Some name

    /// `Some true/false` from `git merge-base --is-ancestor`; `None` when Git
    /// could not answer (an unknown revision, no repository).
    let isAncestor cwd (ancestor: string) (descendant: string) =
        let info = ProcessStartInfo("git", [ "merge-base"; "--is-ancestor"; ancestor; descendant ])
        info.WorkingDirectory <- cwd
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info.UseShellExecute <- false

        try
            use p = Process.Start info
            p.StandardOutput.ReadToEnd() |> ignore
            p.StandardError.ReadToEnd() |> ignore
            p.WaitForExit()

            match p.ExitCode with
            | 0 -> Some true
            | 1 -> Some false
            | _ -> None
        with :? ComponentModel.Win32Exception ->
            None

    /// Commits reachable from `candidate` but not `baseline`, oldest first.
    let commits cwd (baseline: string) (candidate: string) =
        run cwd [ "rev-list"; "--reverse"; baseline + ".." + candidate ]
        |> Result.map (fun out -> out.Split('\n') |> Array.map _.Trim() |> Array.filter (fun l -> l.Length > 0) |> Array.toList)
    let resolve cwd (revision: string) = run cwd [ "rev-parse"; "--verify"; revision + "^{commit}" ]
    let remoteUrl cwd = run cwd [ "remote"; "get-url"; "origin" ] |> Result.toOption

    /// Create `branch` at `baseline` in a new worktree at `path`.
    let createWorktree cwd (branch: string) (path: string) (baseline: string) =
        run cwd [ "worktree"; "add"; "-b"; branch; path; baseline ]

    let removeWorktree cwd (path: string) = run cwd [ "worktree"; "remove"; path ]

    /// Undo a worktree this process has just created: nobody has worked in it,
    /// so what a checkout hook left there goes too. The branch goes only while
    /// it still points at `baseline`; one with a commit of its own is kept.
    let discardWorktree cwd (branch: string) (path: string) (baseline: string) =
        run cwd [ "worktree"; "remove"; "--force"; path ]
        |> Result.mapError (fun e -> $"the worktree {path} and its branch {branch} were left behind: {e}")
        |> Result.bind (fun _ ->
            run cwd [ "update-ref"; "-d"; "refs/heads/" + branch; baseline ]
            |> Result.mapError (fun _ -> $"the branch {branch} was kept, because it no longer points at {baseline}"))
        |> Result.map ignore

    /// Resources mutated since the baseline: committed changes plus the
    /// working tree (including untracked files) of the workspace.
    let changedPaths cwd (baseline: string) =
        run cwd [ "diff"; "--name-only"; baseline ]
        |> Result.bind (fun committedAndTracked ->
            run cwd [ "ls-files"; "--others"; "--exclude-standard" ]
            |> Result.map (fun untracked ->
                (committedAndTracked.Split('\n') |> Array.toList) @ (untracked.Split('\n') |> Array.toList)
                |> List.map _.Trim()
                |> List.filter (fun p -> p.Length > 0)
                |> List.distinct
                |> List.sort))

    /// Whether the workspace has changes no commit captures (Praxis state
    /// under `.ros/` excluded). A rename counts when either of its names lies
    /// outside `.ros/`: a file appeared, or disappeared, there.
    let hasUncommittedChanges cwd =
        // With -z a path is written as it is, and an entry for a rename or a
        // copy is followed by the name the file came from.
        let rec paths entries =
            match entries with
            | (entry: string) :: from :: rest when entry.Length > 3 && entry.Substring(0, 2).IndexOfAny [| 'R'; 'C' |] >= 0 ->
                entry.Substring 3 :: (if entry.Substring(0, 2).Contains 'R' then [ from ] else []) @ paths rest
            | entry :: rest when entry.Length > 3 -> entry.Substring 3 :: paths rest
            | _ :: rest -> paths rest
            | [] -> []

        output cwd [ "status"; "--porcelain"; "-z" ]
        |> Result.map (fun out ->
            out.Split '\000' |> Array.toList |> paths |> List.exists (fun p -> not (p.StartsWith(".ros/", StringComparison.Ordinal))))
        |> Result.defaultValue false

    /// Content digest of a file, as evaluator-closure evidence.
    let fileDigest (path: string) =
        try
            if File.Exists path then
                use stream = File.OpenRead path
                Ok("sha256:" + Convert.ToHexString(SHA256.HashData stream).ToLowerInvariant())
            else
                Error $"{path} does not exist"
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Error $"{path} is a symbolic link whose target {FileInfo(path).LinkTarget} does not exist"
        | :? IOException
        | :? UnauthorizedAccessException as ex -> Error $"{path} cannot be read: {ex.Message}"

    /// Whether Git tracks the file. A new worktree holds tracked files only.
    let isTracked cwd (path: string) = run cwd [ "ls-files"; "--error-unmatch"; "--"; path ] |> Result.isOk

    /// Whether the commit holds a file at this repository path.
    let holdsFile cwd (commit: string) (path: string) = run cwd [ "cat-file"; "-t"; commit + ":" + path ] = Ok "blob"

    let relativeTo (root: string) (path: string) =
        Path.GetRelativePath(root, path).Replace('\\', '/')
