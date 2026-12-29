namespace Praxis.Domain.Execution

open System

/// The one list of transition names Praxis knows. A human-only rule protects
/// a transition by its name, so a name outside this list protects nothing.
[<RequireQualifiedAccess>]
module TransitionNames =
    /// The transitions Ordo's legal actions define, in Ordo's order.
    let ordo =
        [ "step.start"
          "step.retry"
          "step.reconcile"
          "step.observe"
          "scope.resolve"
          "scope.expand"
          "execution.checkpoint"
          "execution.block"
          "execution.resume"
          "execution.complete"
          "execution.abandon" ]

    /// The transitions Praxis adds. This is the list to hand to Ordo's
    /// contract reader once the pinned Ordo accepts a host's own names.
    let praxis =
        [ "step.declare"
          "execution.evaluate"
          "execution.launch"
          "execution.rebind"
          "workspace.cleanup" ]

    let all = ordo @ praxis

    /// The names given that match no transition, each once.
    let unknown (names: string list) =
        names |> List.filter (fun name -> not (List.contains name all)) |> List.distinct

    let private lastSegment (name: string) = name.Substring(name.LastIndexOf '.' + 1)

    /// The known name probably meant: the same name in another case, or the
    /// one name with the same last word.
    let private meant (name: string) =
        let given = name.Trim().ToLowerInvariant()

        match List.contains given all, all |> List.filter (fun known -> lastSegment known = lastSegment given) with
        | true, _ -> Some given
        | false, [ one ] -> Some one
        | _ -> None

    let private described (name: string) =
        match meant name with
        | Some known -> $"'{name}' (did you mean '{known}'?)"
        | None -> $"'{name}'"

    /// Why a new contract with these unknown names is refused.
    let refusal (names: string list) =
        $"""human-only names no transition Praxis knows: {names |> List.map described |> String.concat ", "}. The transitions are: {String.concat ", " all}"""

    /// What to say about an execution already recorded with unknown names.
    let warning (names: string list) =
        $"""the human-only rule for {names |> List.map described |> String.concat ", "} matches no transition, so it protects nothing; start a new execution with the right name to protect it"""
