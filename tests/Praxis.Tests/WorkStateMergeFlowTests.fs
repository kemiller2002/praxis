namespace Praxis.Tests

open System.IO
open System.Text.Json.Nodes
open Praxis.Domain.Work

/// PRAXIS-STATE-MERGE-01 and BUG-WORK-ID-COLLISION: real repositories, real
/// `praxis` writes on diverging branches, merged only through the supported
/// `work history merge --apply`. No test edits Praxis state by hand.
[<RequireQualifiedAccess>]
module WorkStateMergeFlowTests =
    let private t name run = { Name = "work state merge: " + name; Run = run }
    let private statePaths = [ ".ros/context/current.json"; ".ros/events/events.jsonl"; ".ros/work/queue.json"; ".ros/work/queue.md" ]
    let private identity = [ "-c"; "user.name=Test"; "-c"; "user.email=test@example.invalid" ]
    /// Every command runs as one declared agent, so checkpoints can select its execution.
    let private actor = [ "ROS_ACTOR_KIND", "agent"; "ROS_ACTOR", "fixture/state-merge" ]
    let private praxis root arguments =
        let result = CliHarness.rosWith root actor arguments
        if result.Exit <> 0 then failwith $"praxis {System.String.Join(' ', arguments)} exited {result.Exit}: {result.Err}{result.Out}"
        result
    let private gitAs root arguments = CliHarness.git root (identity @ arguments) |> ignore

    /// Commit everything and publish it, so `work checkpoint` can verify durability.
    let private publish root message =
        CliHarness.commitAll root message
        CliHarness.git root [ "push"; "-q"; "-u"; "origin"; "HEAD" ] |> ignore

    /// A repository initialized by the real CLI with a local bare `origin`.
    let private repository test =
        let root = CliHarness.initializedRepository "praxis-state-merge" None
        let remote = CliHarness.temporaryDirectory "praxis-state-merge-origin"
        CliHarness.git root [ "config"; "gc.auto"; "0" ] |> ignore
        CliHarness.git root [ "config"; "maintenance.auto"; "false" ] |> ignore
        try
            CliHarness.git remote [ "init"; "-q"; "--bare" ] |> ignore
            CliHarness.git root [ "remote"; "add"; "origin"; remote ] |> ignore
            CliHarness.git root [ "push"; "-q"; "-u"; "origin"; "main" ] |> ignore
            test root
        finally
            CliHarness.removeTemporaryGitDirectory root
            CliHarness.removeTemporaryGitDirectory remote

    let private queueIds root =
        (JsonNode.Parse(CliHarness.read root ".ros/work/queue.json")["items"] :?> JsonArray)
        |> Seq.map (fun item -> item["id"].GetValue<string>())
        |> Seq.toList

    /// `praxis add` (generated ID unless one is given), ready, start; returns the ID.
    let private start root (title: string) (explicitId: string option) =
        let before = queueIds root
        praxis root ([ "add"; title ] @ (explicitId |> Option.map (fun id -> [ "--id"; id ]) |> Option.defaultValue [])) |> ignore
        let id = queueIds root |> List.except before |> Assert.single
        praxis root [ "work"; "backlog-transition"; "--action"; "ready"; "--id"; id; "--occurred-at"; CliHarness.now () ] |> ignore
        praxis root [ "work"; "start"; "--id"; id; "--occurred-at"; CliHarness.now () ] |> ignore
        CliHarness.write root $"work/{id}.txt" id
        publish root $"start {id}"
        id

    /// Durable checkpoint then completion, as AGENTS.md orders them.
    let private complete root id =
        praxis root [ "work"; "checkpoint"; "--id"; id; "--occurred-at"; CliHarness.now (); "--summary"; "done"; "--next-action"; "complete" ] |> ignore
        praxis root [ "work"; "complete"; "--id"; id; "--occurred-at"; CliHarness.now (); "--evidence"; $"implementation=work/{id}.txt"; "--evidence"; $"tests=work/{id}.txt" ] |> ignore
        publish root $"complete {id}"

    let private unmerged root = CliHarness.git root [ "diff"; "--name-only"; "--diff-filter=U" ]

    /// `git merge`, then only the supported command for Praxis state; returns the
    /// state paths that conflicted. Fails on anything left unmerged.
    let private mergeWithPraxis root (branch: string) =
        CliHarness.run "git" ([ "-C"; root ] @ identity @ [ "merge"; "--no-commit"; "--no-ff"; branch ]) [] |> ignore
        let conflicted = (unmerged root).Split('\n', System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList
        if not conflicted.IsEmpty then
            praxis root [ "work"; "history"; "merge"; "--apply" ] |> ignore
            CliHarness.git root ([ "add"; "--" ] @ statePaths) |> ignore
        Assert.equal "" (unmerged root)
        gitAs root [ "commit"; "-q"; "--no-edit" ]
        CliHarness.git root [ "push"; "-q"; "-u"; "origin"; "HEAD" ] |> ignore
        conflicted

    let private workItems root =
        (JsonNode.Parse(CliHarness.read root ".ros/context/current.json")["workItems"] :?> JsonArray)
        |> Seq.map (fun item -> item["id"].GetValue<string>(), item :?> JsonObject)
        |> Map.ofSeq

    let private state (item: JsonObject) = item["state"].GetValue<string>()

    let private executions (item: JsonObject) =
        match item["telemetryExecutionIds"] with
        | :? JsonArray as ids -> ids |> Seq.map _.GetValue<string>() |> Seq.toList
        | _ -> []

    let private identityTests =
        let view context backlog = { ContextItems = Map.ofList context; BacklogRows = Map.ofList backlog }
        let baseline = view [ "WI-0001", "base" ] [ "WI-0001", "base row" ]
        [ t "collision detector reports an ID both sides added as different records" (fun () ->
              let left = view [ "WI-0001", "base" ] [ "WI-0001", "base row"; "WI-0002", "left row" ]
              let right = view [ "WI-0001", "base"; "WI-0002", "right item" ] [ "WI-0001", "base row"; "WI-0002", "right row" ]
              Assert.equal [ "WI-0002" ] (WorkIdCollision.detect baseline left right))
          t "collision detector ignores identical additions, one-sided additions and shared base IDs" (fun () ->
              let left = view [ "WI-0001", "changed" ] [ "WI-0001", "base row"; "WI-0002", "same"; "WI-0003", "left only" ]
              let right = view [ "WI-0001", "changed again" ] [ "WI-0001", "base row"; "WI-0002", "same" ]
              Assert.empty (WorkIdCollision.detect baseline left right)) ]

    let tests =
        identityTests
        @ [ t "ordinary flow: a branch that merges main twice while main completes other items needs no hand edits" (fun () ->
                repository (fun root ->
                    CliHarness.git root [ "checkout"; "-qb"; "feature" ] |> ignore
                    let feature = start root "feature work" None
                    CliHarness.git root [ "checkout"; "-q"; "main" ] |> ignore
                    let first = start root "main work" (Some "WI-0201")
                    complete root first
                    CliHarness.git root [ "checkout"; "-q"; "feature" ] |> ignore
                    Assert.equal (List.sort statePaths) (mergeWithPraxis root "main" |> List.sort)
                    CliHarness.git root [ "checkout"; "-q"; "main" ] |> ignore
                    let second = start root "more main work" (Some "WI-0202")
                    complete root second
                    CliHarness.git root [ "checkout"; "-q"; "feature" ] |> ignore
                    // The regression: Git merges events cleanly and only the context
                    // conflicts. The command used to refuse unless both history files conflicted.
                    let conflicted = mergeWithPraxis root "main"
                    Assert.isTrue (List.contains ".ros/context/current.json" conflicted) $"context must conflict: {conflicted}"
                    Assert.isTrue (not (List.contains ".ros/events/events.jsonl" conflicted)) $"events must merge cleanly: {conflicted}"
                    complete root feature
                    CliHarness.git root [ "checkout"; "-q"; "main" ] |> ignore
                    mergeWithPraxis root "feature" |> ignore
                    praxis root [ "validate" ] |> ignore
                    let items = workItems root
                    for id in [ feature; first; second ] do
                        Assert.equal "complete" (state items[id])
                        Assert.isTrue (not (executions items[id]).IsEmpty) $"{id} lost its execution links"))
            t "criss-cross history (two merge bases) merges through a virtual base" (fun () ->
                repository (fun root ->
                    CliHarness.git root [ "checkout"; "-qb"; "right" ] |> ignore
                    let right = start root "right work" (Some "WI-0201")
                    CliHarness.git root [ "checkout"; "-q"; "main" ] |> ignore
                    let left = start root "left work" (Some "WI-0101")
                    let leftTip, rightTip = CliHarness.git root [ "rev-parse"; "main" ], CliHarness.git root [ "rev-parse"; "right" ]
                    mergeWithPraxis root rightTip |> ignore
                    CliHarness.git root [ "checkout"; "-q"; "right" ] |> ignore
                    mergeWithPraxis root leftTip |> ignore
                    complete root right
                    CliHarness.git root [ "checkout"; "-q"; "main" ] |> ignore
                    complete root left
                    let bases = CliHarness.git root [ "merge-base"; "--all"; "main"; "right" ]
                    Assert.equal 2 (bases.Split('\n').Length)
                    mergeWithPraxis root "right" |> ignore
                    praxis root [ "validate" ] |> ignore
                    let items = workItems root
                    Assert.equal [ "complete"; "complete" ] [ state items[left]; state items[right] ]))
            t "generated ID collision is refused at merge and reported by validate against ROS_BASE_REF" (fun () ->
                repository (fun root ->
                    CliHarness.git root [ "checkout"; "-qb"; "other" ] |> ignore
                    let theirs = start root "their obligation" None
                    complete root theirs
                    CliHarness.git root [ "checkout"; "-q"; "main" ] |> ignore
                    let ours = start root "our obligation" None
                    Assert.equal theirs ours
                    let validation = CliHarness.rosWith root (actor @ [ "ROS_BASE_REF", "other" ]) [ "validate" ]
                    Assert.equal 1 validation.Exit
                    Assert.isTrue (validation.Err.Contains $"work-item ID collision: '{ours}'") validation.Err
                    let merge = CliHarness.run "git" ([ "-C"; root ] @ identity @ [ "merge"; "--no-commit"; "other" ]) []
                    Assert.equal 1 merge.Exit
                    let before = statePaths |> List.map (CliHarness.read root)
                    let refused = CliHarness.rosWith root actor [ "work"; "history"; "merge"; "--apply" ]
                    Assert.equal 1 refused.Exit
                    Assert.isTrue (refused.Err.Contains $"ID collision {ours}") refused.Err
                    Assert.equal before (statePaths |> List.map (CliHarness.read root))))
            t "a generated ID skips IDs already taken on ROS_BASE_REF and the fetched upstream" (fun () ->
                repository (fun root ->
                    CliHarness.git root [ "checkout"; "-qb"; "feature" ] |> ignore
                    CliHarness.git root [ "checkout"; "-q"; "main" ] |> ignore
                    let landed = start root "landed on main" None
                    CliHarness.git root [ "fetch"; "-q"; "origin" ] |> ignore
                    CliHarness.git root [ "checkout"; "-q"; "feature" ] |> ignore
                    // The upstream (origin/main, from ros.json upstreamSync) already holds `landed`.
                    praxis root [ "add"; "feature obligation" ] |> ignore
                    let generated = queueIds root |> List.last
                    Assert.isTrue (generated <> landed) $"generated {generated} collides with {landed}"
                    // ROS_BASE_REF alone is also honoured.
                    CliHarness.git root [ "branch"; "-q"; "base"; "main" ] |> ignore
                    CliHarness.git root [ "remote"; "remove"; "origin" ] |> ignore
                    CliHarness.rosWith root (actor @ [ "ROS_BASE_REF", "base" ]) [ "add"; "second obligation" ] |> ignore
                    let next = queueIds root |> List.last
                    Assert.isTrue (not (List.contains next [ landed; generated ])) $"generated {next} collides")) ]
