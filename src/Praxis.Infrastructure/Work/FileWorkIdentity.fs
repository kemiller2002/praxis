namespace Praxis.Infrastructure.Work

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Praxis.Domain.Work
open Praxis.Infrastructure.Json

/// Reads work-item identity views from the working tree and from commits, for
/// BUG-WORK-ID-COLLISION. Every decision is `WorkIdCollision`'s; this module
/// only gathers Git and file observations.
[<RequireQualifiedAccess>]
module FileWorkIdentity =
    let private contextPath = ".ros/context/current.json"
    let private queuePath = ".ros/work/queue.json"
    let private timeout = TimeSpan.FromSeconds 60.0

    let private git root arguments =
        match ClaimProcess.run "git" root [] None timeout arguments with
        | Ok result when result.ExitCode = 0 -> Some(result.Stdout.Trim())
        | _ -> None

    let private normalized (node: JsonNode) =
        if isNull node then "null" else CanonicalJson.stabilize node |> CanonicalJson.serializeCompact

    let private readRecords (field: string) (json: string) =
        match JsonNode.Parse json with
        | :? JsonObject as root ->
            match root[field] with
            | :? JsonArray as items ->
                items
                |> Seq.choose (function
                    | :? JsonObject as item ->
                        match item["id"] with
                        | :? JsonValue as id -> Some(id.GetValue<string>(), normalized item)
                        | _ -> None
                    | _ -> None)
                |> Map.ofSeq
            | _ -> Map.empty
        | _ -> Map.empty

    /// An unreadable store holds no records to compare; `validate` reports
    /// what is wrong with it.
    let private records (field: string) (text: string option) =
        try
            text |> Option.map (readRecords field) |> Option.defaultValue Map.empty
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? ArgumentException -> Map.empty

    let private viewOf (read: string -> string option) : WorkIdentityView =
        { ContextItems = records "workItems" (read contextPath)
          BacklogRows = records "items" (read queuePath) }

    /// The working tree's view: what this branch will contribute.
    let working (root: string) =
        viewOf (fun path ->
            let file = Path.Combine(root, path)
            if File.Exists file then Some(File.ReadAllText file) else None)

    /// A commit's view; a missing file is an empty store.
    let at (root: string) (revision: string) =
        viewOf (fun path -> git root [ "show"; $"{revision}:{path}" ])

    let private resolve root (reference: string) =
        if String.IsNullOrWhiteSpace reference then None
        else git root [ "rev-parse"; "--verify"; "-q"; reference + "^{commit}" ]

    /// `$ROS_BASE_REF` when it resolves to a commit.
    let baseRef root =
        Environment.GetEnvironmentVariable "ROS_BASE_REF" |> Option.ofObj |> Option.bind (resolve root)

    /// IDs this branch added that the base ref also added since their merge
    /// base, as different records: the merge would collide. Empty when
    /// `$ROS_BASE_REF` is unset or unresolvable (the same optional-range rule
    /// every other `ROS_BASE_REF` check follows).
    let baseRefCollisions (root: string) : (string * string) list =
        match baseRef root with
        | None -> []
        | Some baseCommit ->
            match git root [ "merge-base"; "HEAD"; baseCommit ] with
            | None -> []
            | Some mergeBase ->
                WorkIdCollision.detect (at root mergeBase) (working root) (at root baseCommit)
                |> List.map (fun id -> id, baseCommit)

    /// `validate` findings (path, field, message) for `baseRefCollisions`.
    let collisionFindings (root: string) =
        baseRefCollisions root
        |> List.map (fun (id, baseCommit) ->
            ".ros/work/queue.json", id,
            $"work-item ID collision: '{id}' was also created on ROS_BASE_REF ({baseCommit.Substring(0, 12)}) as a different record; the merge would refuse. Renumber this branch's record (re-capture it under a new ID) before merging")

    /// IDs already taken on the shared line of history (`$ROS_BASE_REF`, and the
    /// configured upstream's last fetched head), so a generated ID avoids them
    /// (`praxis add`, BUG-WORK-ID-COLLISION).
    /// Best effort: an unavailable reference contributes nothing.
    let referenceIds (root: string) : Set<string> =
        let upstream =
            FileWorkClaims.readWorktreePolicy root
            |> Result.toOption
            |> Option.bind (fun policy -> resolve root $"refs/remotes/{fst policy.Upstream}/{snd policy.Upstream}")
        [ baseRef root; upstream ]
        |> List.choose id
        |> List.distinct
        |> List.map (at root >> WorkIdCollision.ids)
        |> Set.unionMany
