namespace Praxis.Contracts.Execution

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open Praxis.Domain.Execution

/// The `ordo.execution/1` wire shapes as Praxis persists them under
/// `.ros/executions/<execution-id>/`: `envelope.json` (materialized current
/// envelope) and `events.jsonl` (append-only step ledger and transitions).
[<RequireQualifiedAccess>]
module ExecutionJson =
    [<Literal>]
    let Schema = "ordo.execution/1"

    let options =
        JsonSerializerOptions(WriteIndented = true, IndentSize = 2, Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    let compact =
        JsonSerializerOptions(WriteIndented = false, Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    let private str (v: string) : JsonNode = JsonValue.Create v
    let private opt (v: string option) : JsonNode = v |> Option.map str |> Option.toObj
    let private arr (xs: JsonNode list) : JsonNode = (let a = JsonArray() in xs |> List.iter a.Add; a)

    let private obj (fields: (string * JsonNode) list) : JsonNode =
        let o = JsonObject()
        fields |> List.iter (fun (k, v) -> o[k] <- v)
        o

    let timestamp (at: DateTimeOffset) = at.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)

    let rec expected (e: ExpectedReceipt) : JsonNode =
        match e with
        | ExpectedReceipt.ArtifactExists r -> obj [ "kind", str "artifact-exists"; "reference", str r ]
        | ExpectedReceipt.ArtifactIdentity(r, d) -> obj [ "kind", str "artifact-identity"; "reference", str r; "digest", str d ]
        | ExpectedReceipt.ArtifactAbsent r -> obj [ "kind", str "artifact-absent"; "reference", str r ]
        | ExpectedReceipt.CommandSucceeded c -> obj [ "kind", str "command-succeeded"; "command", str c ]
        | ExpectedReceipt.StateEquals(k, v) -> obj [ "kind", str "state-equals"; "key", str k; "value", str v ]
        | ExpectedReceipt.ConformsToContract(r, c) -> obj [ "kind", str "conforms-to-contract"; "reference", str r; "contract", str c ]
        | ExpectedReceipt.VerificationSatisfied fp -> obj [ "kind", str "verification-satisfied"; "evaluator", str fp ]
        | ExpectedReceipt.TransitionObserved t -> obj [ "kind", str "transition-observed"; "transition", str t ]
        | ExpectedReceipt.AllOf parts -> obj [ "kind", str "all-of"; "receipts", arr (parts |> List.map expected) ]

    let fact (f: ObservedFact) : JsonNode =
        match f with
        | ObservedFact.ArtifactObserved(r, d) -> obj [ "kind", str "artifact-observed"; "reference", str r; "digest", opt d ]
        | ObservedFact.ArtifactNotFound r -> obj [ "kind", str "artifact-not-found"; "reference", str r ]
        | ObservedFact.CommandExited(c, code) -> obj [ "kind", str "command-exited"; "command", str c; "exitCode", JsonValue.Create code ]
        | ObservedFact.CommandOutcomeUnknown(c, why) -> obj [ "kind", str "command-outcome-unknown"; "command", str c; "reason", str why ]
        | ObservedFact.StateObserved(k, v) -> obj [ "kind", str "state-observed"; "key", str k; "value", str v ]
        | ObservedFact.ContractChecked(r, c, ok) ->
            obj [ "kind", str "contract-checked"; "reference", str r; "contract", str c; "conforms", JsonValue.Create ok ]
        | ObservedFact.VerificationObserved(fp, passed) ->
            obj [ "kind", str "verification-observed"; "evaluator", str fp; "passed", JsonValue.Create passed ]
        | ObservedFact.TransitionRecorded t -> obj [ "kind", str "transition-recorded"; "transition", str t ]
        | ObservedFact.Unobservable(s, why) -> obj [ "kind", str "unobservable"; "subject", str s; "reason", str why ]

    let observed (o: ObservedReceipt) : JsonNode =
        let source, observer =
            match o.Source with
            | ObservationSource.Host x -> "host", x
            | ObservationSource.Independent x -> "independent", x
            | ObservationSource.SelfReported x -> "self-reported", x

        obj [ "source", str source; "observer", str observer; "facts", arr (o.Facts |> List.map fact); "narrative", opt o.Narrative ]

    let rec result (r: ReceiptResult) : JsonNode =
        obj
            [ "result", str (ReceiptOutcome.toWire r.Outcome)
              "expected", expected r.Expected
              "reason", opt r.Reason
              "evidence", arr (r.Evidence |> List.map fact)
              "constituents", arr (r.Constituents |> List.map result) ]

    // ---- reading (receipts come from hosts and operators as JSON) ----

    let private member' (name: string) (node: JsonNode) =
        match node with
        | :? JsonObject as o ->
            let mutable found: JsonNode = null
            if o.TryGetPropertyValue(name, &found) then Option.ofObj found else None
        | _ -> None

    let private text name node =
        match member' name node with
        | Some(:? JsonValue as v) ->
            match v.TryGetValue<string>() with
            | true, s -> Ok s
            | _ -> Error $"{name} must be a string"
        | _ -> Error $"{name} is required"

    let private optionalText name node =
        match member' name node with
        | Some(:? JsonValue as v) ->
            match v.TryGetValue<string>() with
            | true, s -> Some s
            | _ -> None
        | _ -> None

    let private boolean name node =
        match member' name node with
        | Some(:? JsonValue as v) ->
            match v.TryGetValue<bool>() with
            | true, b -> Ok b
            | _ -> Error $"{name} must be a boolean"
        | _ -> Error $"{name} is required"

    let private integer name node =
        match member' name node with
        | Some(:? JsonValue as v) ->
            match v.TryGetValue<int>() with
            | true, n -> Ok n
            | _ -> Error $"{name} must be an integer"
        | _ -> Error $"{name} is required"

    let private items name node =
        match member' name node with
        | Some(:? JsonArray as a) -> a |> Seq.map (fun x -> x) |> Seq.toList
        | _ -> []

    let private traverse f xs =
        List.foldBack (fun x acc -> Result.bind (fun ys -> f x |> Result.map (fun y -> y :: ys)) acc) xs (Ok [])

    let private both (a: Result<'a, string>) (b: Result<'b, string>) = Result.bind (fun x -> Result.map (fun y -> x, y) b) a

    let rec readExpected (node: JsonNode) : Result<ExpectedReceipt, string> =
        text "kind" node
        |> Result.bind (fun kind ->
            match kind with
            | "artifact-exists" -> text "reference" node |> Result.map ExpectedReceipt.ArtifactExists
            | "artifact-absent" -> text "reference" node |> Result.map ExpectedReceipt.ArtifactAbsent
            | "artifact-identity" -> both (text "reference" node) (text "digest" node) |> Result.map ExpectedReceipt.ArtifactIdentity
            | "command-succeeded" -> text "command" node |> Result.map ExpectedReceipt.CommandSucceeded
            | "state-equals" -> both (text "key" node) (text "value" node) |> Result.map ExpectedReceipt.StateEquals
            | "conforms-to-contract" -> both (text "reference" node) (text "contract" node) |> Result.map ExpectedReceipt.ConformsToContract
            | "verification-satisfied" -> text "evaluator" node |> Result.map ExpectedReceipt.VerificationSatisfied
            | "transition-observed" -> text "transition" node |> Result.map ExpectedReceipt.TransitionObserved
            | "all-of" -> items "receipts" node |> traverse readExpected |> Result.map ExpectedReceipt.AllOf
            | other -> Error $"unknown expected receipt kind '{other}'")

    let readFact (node: JsonNode) : Result<ObservedFact, string> =
        text "kind" node
        |> Result.bind (fun kind ->
            match kind with
            | "artifact-observed" -> text "reference" node |> Result.map (fun r -> ObservedFact.ArtifactObserved(r, optionalText "digest" node))
            | "artifact-not-found" -> text "reference" node |> Result.map ObservedFact.ArtifactNotFound
            | "command-exited" -> both (text "command" node) (integer "exitCode" node) |> Result.map ObservedFact.CommandExited
            | "command-outcome-unknown" -> both (text "command" node) (text "reason" node) |> Result.map ObservedFact.CommandOutcomeUnknown
            | "state-observed" -> both (text "key" node) (text "value" node) |> Result.map ObservedFact.StateObserved
            | "contract-checked" ->
                both (both (text "reference" node) (text "contract" node)) (boolean "conforms" node)
                |> Result.map (fun ((r, c), ok) -> ObservedFact.ContractChecked(r, c, ok))
            | "verification-observed" -> both (text "evaluator" node) (boolean "passed" node) |> Result.map ObservedFact.VerificationObserved
            | "transition-recorded" -> text "transition" node |> Result.map ObservedFact.TransitionRecorded
            | "unobservable" -> both (text "subject" node) (text "reason" node) |> Result.map ObservedFact.Unobservable
            | other -> Error $"unknown observed fact kind '{other}'")

    let readObserved (node: JsonNode) : Result<ObservedReceipt, string> =
        let source =
            match optionalText "source" node, optionalText "observer" node |> Option.defaultValue "unknown" with
            | Some "host", o -> Ok(ObservationSource.Host o)
            | Some "independent", o -> Ok(ObservationSource.Independent o)
            | Some "self-reported", o
            | None, o -> Ok(ObservationSource.SelfReported o)
            | Some other, _ -> Error $"unknown observation source '{other}'"

        both source (items "facts" node |> traverse readFact)
        |> Result.map (fun (s, facts) -> { Source = s; Facts = facts; Narrative = optionalText "narrative" node })

    let rec readResult (node: JsonNode) : Result<ReceiptResult, string> =
        both (member' "expected" node |> Option.map readExpected |> Option.defaultValue (Error "expected is required")) (text "result" node)
        |> Result.bind (fun (e, outcome) ->
            let parsed =
                match outcome with
                | "match" -> Ok ReceiptOutcome.Match
                | "mismatch" -> Ok ReceiptOutcome.Mismatch
                | "indeterminate" -> Ok ReceiptOutcome.Indeterminate
                | other -> Error $"unknown receipt result '{other}'"

            both parsed (both (items "evidence" node |> traverse readFact) (items "constituents" node |> traverse readResult))
            |> Result.map (fun (o, (evidence, constituents)) ->
                { Expected = e
                  Outcome = o
                  Reason = optionalText "reason" node
                  Evidence = evidence
                  Constituents = constituents }))

    // ---- envelope ----

    let private boundary (b: MutationBoundary) : JsonNode =
        obj
            [ "scopes", arr (b.Scopes |> List.map str)
              "projections", arr (b.Projections |> List.map (fun p -> obj [ "scope", str p.Scope; "patterns", arr (p.Patterns |> List.map str) ]))
              "evaluatorReferences", arr (b.EvaluatorReferences |> List.map str) ]

    let private evaluator (e: EvaluatorIdentity) : JsonNode =
        obj
            [ "fingerprint", str e.Fingerprint
              "inputs", arr (e.Inputs |> List.map (fun i -> obj [ "kind", str i.Kind; "reference", str i.Reference; "digest", str i.Digest ])) ]

    let private containmentEvidence (c: Containment) : JsonNode =
        match c with
        | Containment.HostEnforced(m, rs, ev) -> obj [ "mechanism", str m; "restrictions", arr (rs |> List.map str); "evidence", arr (ev |> List.map str) ]
        | Containment.SemanticOnly m -> obj [ "mechanism", str m; "restrictions", arr []; "evidence", arr [] ]
        | Containment.Unknown -> null

    /// `praxis.containment/1`: the per-restriction profile, stable for
    /// security analysis (Tutela) without redefining execution semantics
    /// (PRX-SEC-014).
    let containmentProfile (p: ContainmentProfile) : JsonNode =
        obj
            [ "schema", str "praxis.containment/1"
              "source", opt p.Source
              "hostEnforced", JsonValue.Create(not (ContainmentProfile.enforced p).IsEmpty)
              "restrictions",
              arr (
                  p.Restrictions
                  |> List.map (fun r ->
                      obj
                          [ "dimension", str r.Dimension
                            "status", str (RestrictionStatus.toWire r.Status)
                            "mechanism", opt r.Mechanism
                            "evidence", opt r.Evidence ])
              ) ]

    let envelope (e: ExecutionEnvelope) : JsonNode =
        let reason =
            match e.State with
            | ExecutionState.Blocked r
            | ExecutionState.Failed r
            | ExecutionState.Abandoned r -> Some r
            | _ -> None

        obj
            [ "schema", str Schema
              "executionId", str e.ExecutionId
              "workItem", str e.WorkItem
              "actor",
              obj
                  [ "id", str e.Actor.Id
                    "kind", str e.Actor.Kind
                    "provider", opt e.Actor.Provider
                    "model", opt e.Actor.Model
                    "runtime", opt e.Actor.Runtime ]
              "role", str (ExecutionRole.toWire e.Authority.Role)
              "capabilities", arr (RoleAuthority.effective e.Authority |> Set.toList |> List.map (Capability.toWire >> str))
              "prohibitions", arr (e.Authority.Prohibits |> Set.toList |> List.map (Capability.toWire >> str))
              "baselineRevision", str e.BaselineRevision
              "candidateRevision", opt e.CandidateRevision
              "workspace", opt (e.Workspace |> Option.map _.Id)
              "workspaceBinding",
              (match e.Workspace with
               | Some w -> obj [ "id", str w.Id; "branch", opt w.Branch; "path", opt w.Path; "mechanism", str w.Mechanism ]
               | None -> null)
              "containment", str (Containment.toWire e.Containment)
              "containmentDetail", containmentEvidence e.Containment
              "securitySandbox", JsonValue.Create(Containment.isSecuritySandbox e.Containment)
              "mutationBoundary", boundary e.Boundary
              "evaluator", (e.Evaluator |> Option.map evaluator |> Option.toObj)
              "humanOnlyTransitions", arr (e.HumanOnlyTransitions |> List.map str)
              "parentExecution", opt e.Parent
              "startedAt", str (timestamp e.StartedAt)
              "state", str (ExecutionState.toWire e.State)
              "stateReason", opt reason
              "origin", (let kind, reference = ExecutionOrigin.toWire e.Origin in obj [ "kind", str kind; "reference", opt reference ])
              "containmentProfile", containmentProfile e.ContainmentProfile
              "evaluatorCommand", opt e.EvaluatorCommand ]
        |> fun node ->
            // Additive (I7): written only when the host reported either value,
            // so envelopes of hosts without them keep their exact shape.
            if not (ProviderSession.isEmpty e.ProviderSession) then
                node["provider"] <- obj [ "sessionId", opt e.ProviderSession.SessionId; "agentInstanceId", opt e.ProviderSession.AgentInstanceId ]

            node

    let private parseTime (raw: string) =
        match DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) with
        | true, t -> Ok t
        | _ -> Error $"'{raw}' is not a timestamp"

    let private readRestrictions (node: JsonNode) =
        items "restrictions" node
        |> traverse (fun r ->
            both (text "dimension" r) (text "status" r)
            |> Result.bind (fun (d, s) ->
                match RestrictionStatus.tryParse s with
                | None -> Error $"unknown restriction status '{s}' (enforced, unavailable, unrestricted, unknown)"
                | Some status ->
                    Ok
                        { Dimension = d
                          Status = status
                          Mechanism = optionalText "mechanism" r
                          Evidence = optionalText "evidence" r }))

    let private readProfile (node: JsonNode) : Result<ContainmentProfile, string> =
        match optionalText "source" node with
        | None -> Ok ContainmentProfile.unknown
        | Some host -> readRestrictions node |> Result.bind (ContainmentProfile.fromReport host)

    /// A host's `praxis.containment-evidence/1` report (PRX-SEC-001/013).
    let readContainmentEvidence (node: JsonNode) : Result<ContainmentProfile, string> =
        match optionalText "schema" node with
        | Some "praxis.containment-evidence/1" -> text "host" node |> Result.bind (fun host -> readRestrictions node |> Result.bind (ContainmentProfile.fromReport host))
        | Some other -> Error $"unsupported containment evidence schema '{other}'; expected praxis.containment-evidence/1"
        | None -> Error "containment evidence needs schema praxis.containment-evidence/1"

    let readEnvelope (node: JsonNode) : Result<ExecutionEnvelope, string> =
        let actorNode = member' "actor" node |> Option.toObj
        let boundaryNode = member' "mutationBoundary" node |> Option.toObj

        let strings name n = items name n |> List.choose (fun x -> match x with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None)

        let role =
            text "role" node
            |> Result.bind (fun r -> ExecutionRole.tryParse r |> Option.map Ok |> Option.defaultValue (Error $"unknown role '{r}'"))

        let evaluatorResult =
            match member' "evaluator" node with
            | Some(:? JsonObject as e) ->
                items "inputs" e
                |> traverse (fun i ->
                    both (both (text "kind" i) (text "reference" i)) (text "digest" i)
                    |> Result.map (fun ((k, r), d) -> { Kind = k; Reference = r; Digest = d }))
                |> Result.bind EvaluatorIdentity.create
                |> Result.map Some
            | _ -> Ok None

        let state =
            let reason = optionalText "stateReason" node |> Option.defaultValue ""

            text "state" node
            |> Result.bind (fun s ->
                match s with
                | "active" -> Ok ExecutionState.Active
                | "blocked" -> Ok(ExecutionState.Blocked reason)
                | "completed" -> Ok ExecutionState.Completed
                | "failed" -> Ok(ExecutionState.Failed reason)
                | "abandoned" -> Ok(ExecutionState.Abandoned reason)
                | "interrupted" -> Ok ExecutionState.Interrupted
                | other -> Error $"unknown execution state '{other}'")

        let workspace =
            match member' "workspaceBinding" node with
            | Some(:? JsonObject as w) ->
                text "id" w
                |> Result.map (fun id ->
                    Some
                        { Id = id
                          Branch = optionalText "branch" w
                          Path = optionalText "path" w
                          Mechanism = optionalText "mechanism" w |> Option.defaultValue "unknown" })
            | _ -> Ok None

        let containment =
            match optionalText "containment" node, member' "containmentDetail" node with
            | Some "semantic-only", Some d -> Containment.SemanticOnly(optionalText "mechanism" d |> Option.defaultValue "unknown")
            | Some "host-enforced", Some d ->
                Containment.HostEnforced(optionalText "mechanism" d |> Option.defaultValue "unknown", strings "restrictions" d, strings "evidence" d)
            | _ -> Containment.Unknown

        both (both (both (text "executionId" node) (text "workItem" node)) (both role evaluatorResult)) (both (both state workspace) (both (text "baselineRevision" node) (text "startedAt" node |> Result.bind parseTime)))
        |> Result.bind (fun (((id, work), (role, ev)), ((st, ws), (baseline, started))) ->
            text "id" actorNode
            |> Result.map (fun actorId ->
                { ExecutionId = id
                  WorkItem = work
                  Actor =
                    { Id = actorId
                      Kind = optionalText "kind" actorNode |> Option.defaultValue "unknown"
                      Provider = optionalText "provider" actorNode
                      Model = optionalText "model" actorNode
                      Runtime = optionalText "runtime" actorNode }
                  Authority = RoleAuthority.defaultFor role
                  BaselineRevision = baseline
                  CandidateRevision = optionalText "candidateRevision" node
                  Workspace = ws
                  Containment = containment
                  Boundary =
                    { Scopes = strings "scopes" boundaryNode
                      Projections =
                        items "projections" boundaryNode
                        |> List.choose (fun p -> optionalText "scope" p |> Option.map (fun s -> { Scope = s; Patterns = strings "patterns" p }))
                      EvaluatorReferences = strings "evaluatorReferences" boundaryNode }
                  Evaluator = ev
                  HumanOnlyTransitions = strings "humanOnlyTransitions" node
                  Parent = optionalText "parentExecution" node
                  StartedAt = started
                  State = st
                  Origin =
                    member' "origin" node
                    |> Option.bind (fun o -> optionalText "kind" o |> Option.bind (fun k -> ExecutionOrigin.tryParse k (optionalText "reference" o)))
                    |> Option.defaultValue ExecutionOrigin.Explicit
                  ContainmentProfile =
                    member' "containmentProfile" node
                    |> Option.bind (fun p -> readProfile p |> Result.toOption)
                    |> Option.defaultValue ContainmentProfile.unknown
                  EvaluatorCommand = optionalText "evaluatorCommand" node
                  ProviderSession =
                    match member' "provider" node with
                    | Some(:? JsonObject as provider) ->
                        { SessionId = optionalText "sessionId" provider
                          AgentInstanceId = optionalText "agentInstanceId" provider }
                    | _ -> ProviderSession.none }))

    // ---- ledger entries ----

    let private reconciliation (r: Reconciliation) =
        match r with
        | Reconciliation.Occurred e -> "occurred", e
        | Reconciliation.DidNotOccur e -> "did-not-occur", e
        | Reconciliation.StillUnknown e -> "unknown", e

    let entry (e: StepEntry) : JsonNode =
        match e with
        | StepEntry.Declared(s, seq, name, deps, exp, safe, at) ->
            obj
                [ "entry", str "declared"
                  "step", str s
                  "sequence", JsonValue.Create seq
                  "name", str name
                  "dependsOn", arr (deps |> List.map str)
                  "expected", expected exp
                  "retrySafe", opt safe
                  "at", str (timestamp at) ]
        | StepEntry.Started(s, n, at) -> obj [ "entry", str "started"; "step", str s; "attempt", JsonValue.Create n; "at", str (timestamp at) ]
        | StepEntry.Observed(s, n, o, r, at) ->
            obj
                [ "entry", str "observed"
                  "step", str s
                  "attempt", JsonValue.Create n
                  "observed", observed o
                  "comparison", result r
                  "at", str (timestamp at) ]
        | StepEntry.Reconciled(s, n, f, at) ->
            let token, detail = reconciliation f

            obj
                [ "entry", str "reconciled"
                  "step", str s
                  "attempt", JsonValue.Create n
                  "finding", str token
                  "detail", str detail
                  "at", str (timestamp at) ]

    let readEntry (node: JsonNode) : Result<StepEntry, string> =
        let at () = text "at" node |> Result.bind parseTime

        text "entry" node
        |> Result.bind (fun kind ->
            match kind with
            | "declared" ->
                both (both (text "step" node) (integer "sequence" node)) (both (text "name" node) (member' "expected" node |> Option.map readExpected |> Option.defaultValue (Error "expected is required")))
                |> Result.bind (fun ((s, seq), (name, exp)) ->
                    at ()
                    |> Result.map (fun t ->
                        let deps = items "dependsOn" node |> List.choose (fun x -> match x with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, d -> Some d | _ -> None) | _ -> None)
                        StepEntry.Declared(s, seq, name, deps, exp, optionalText "retrySafe" node, t)))
            | "started" -> both (both (text "step" node) (integer "attempt" node)) (at ()) |> Result.map (fun ((s, n), t) -> StepEntry.Started(s, n, t))
            | "observed" ->
                both
                    (both (text "step" node) (integer "attempt" node))
                    (both (member' "observed" node |> Option.map readObserved |> Option.defaultValue (Error "observed is required")) (member' "comparison" node |> Option.map readResult |> Option.defaultValue (Error "comparison is required")))
                |> Result.bind (fun ((s, n), (o, r)) -> at () |> Result.map (fun t -> StepEntry.Observed(s, n, o, r, t)))
            | "reconciled" ->
                both (both (text "step" node) (integer "attempt" node)) (both (text "finding" node) (text "detail" node))
                |> Result.bind (fun ((s, n), (finding, detail)) ->
                    let f =
                        match finding with
                        | "occurred" -> Ok(Reconciliation.Occurred detail)
                        | "did-not-occur" -> Ok(Reconciliation.DidNotOccur detail)
                        | "unknown" -> Ok(Reconciliation.StillUnknown detail)
                        | other -> Error $"unknown reconciliation finding '{other}'"

                    both f (at ()) |> Result.map (fun (f, t) -> StepEntry.Reconciled(s, n, f, t)))
            | other -> Error $"unknown ledger entry '{other}'")

    let legalActions (actions: LegalAction list) : JsonNode =
        arr (
            actions
            |> List.map (fun a ->
                obj
                    [ "transition", str a.Transition
                      "target", opt a.Target
                      "available", JsonValue.Create a.Available
                      "reasons", arr (a.Reasons |> List.map str)
                      "actorRequirement", str a.ActorRequirement ])
        )

    let scopeEffect (e: ScopeEffect) : JsonNode =
        let classification =
            match e.Classification with
            | MutationClass.Within s -> "within:" + s
            | MutationClass.Outside -> "outside-boundary"
            | MutationClass.EvaluatorAuthority -> "evaluator-authority"

        obj [ "resource", str e.Resource; "classification", str classification; "explanation", opt e.Explanation ]

    // ---- verification records and entry attribution ----

    let private outcomeFields (o: EvaluationOutcome) =
        match o with
        | EvaluationOutcome.Passed fp -> fp, None, None
        | EvaluationOutcome.Failed(fp, r) -> fp, None, Some r
        | EvaluationOutcome.EvaluatorChanged(fp, current, changed) -> fp, Some current, Some("changed: " + String.concat ", " changed)
        | EvaluationOutcome.EvaluatorUnavailable r -> "", None, Some r

    /// A `verification` ledger record (PRX-VER-002).
    let verification (v: VerificationRecord) : JsonNode =
        let evaluator, current, reason = outcomeFields v.Outcome

        obj
            [ "entry", str "verification"
              "outcome", str (EvaluationOutcome.toWire v.Outcome)
              "evaluator", (if evaluator = "" then null else str evaluator)
              "current", opt current
              "command", str v.Command
              "candidate", opt v.Candidate
              "exitCode", (v.ExitCode |> Option.map (fun c -> JsonValue.Create c :> JsonNode) |> Option.toObj)
              "actor", obj [ "id", str v.ActorId; "kind", str v.ActorKind ]
              "evidence", arr (v.Evidence |> List.map str)
              "reason", opt reason
              "at", str (timestamp v.At) ]

    let readVerification (node: JsonNode) : VerificationRecord option =
        let reason = optionalText "reason" node |> Option.defaultValue ""

        let outcome =
            match optionalText "outcome" node, optionalText "evaluator" node, optionalText "current" node with
            | Some "passed", Some fp, _ -> Some(EvaluationOutcome.Passed fp)
            | Some "failed", Some fp, _ -> Some(EvaluationOutcome.Failed(fp, reason))
            | Some "evaluator-changed", Some fp, Some current -> Some(EvaluationOutcome.EvaluatorChanged(fp, current, []))
            | Some "evaluator-unavailable", _, _ -> Some(EvaluationOutcome.EvaluatorUnavailable reason)
            | _ -> None

        let actor = member' "actor" node

        outcome
        |> Option.map (fun o ->
            { Outcome = o
              Command = optionalText "command" node |> Option.defaultValue ""
              Candidate = optionalText "candidate" node
              ExitCode =
                match member' "exitCode" node with
                | Some(:? JsonValue as v) -> (match v.TryGetValue<int>() with | true, n -> Some n | _ -> None)
                | _ -> None
              ActorId = actor |> Option.bind (optionalText "id") |> Option.defaultValue "unknown"
              ActorKind = actor |> Option.bind (optionalText "kind") |> Option.defaultValue "unknown"
              Evidence = items "evidence" node |> List.choose (fun x -> match x with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None)
              At = optionalText "at" node |> Option.bind (parseTime >> Result.toOption) |> Option.defaultValue DateTimeOffset.MinValue })

    /// A verdict as its ledger holds it: the record and its place in the
    /// repository's recorded order.
    let ledgerVerdict (v: LedgerVerdict) : JsonNode =
        let node = verification v.Record
        v.Sequence |> Option.iter (fun order -> node["sequence"] <- JsonValue.Create order)
        node

    /// `None` for an entry that is not understood. An entry from before the
    /// order was kept has no `sequence`; one that is there but is not a
    /// positive whole number is never read as "no number".
    let readLedgerVerdict (node: JsonNode) : LedgerVerdict option =
        let sequence =
            match node with
            | :? JsonObject as o when o.ContainsKey "sequence" ->
                match o["sequence"] with
                | :? JsonValue as v ->
                    match v.TryGetValue<int64>() with
                    | true, order when order > 0L -> Some(Some order)
                    | _ -> None
                | _ -> None
            | _ -> Some None

        match sequence, readVerification node with
        | Some order, Some record -> Some { Sequence = order; Record = record }
        | _ -> None

    let attribution (a: EntryAttribution) : JsonNode =
        obj
            [ "actor", obj [ "id", str a.ActorId; "kind", str a.ActorKind ]
              "role", str (ExecutionRole.toWire a.Role)
              "revision", opt a.Revision
              "evaluator", opt a.Evaluator ]

    let readAttribution (node: JsonNode) : EntryAttribution option =
        let actor = member' "actor" node

        match actor |> Option.bind (optionalText "id"), optionalText "role" node |> Option.bind ExecutionRole.tryParse with
        | Some id, Some role ->
            Some
                { ActorId = id
                  ActorKind = actor |> Option.bind (optionalText "kind") |> Option.defaultValue "unknown"
                  Role = role
                  Revision = optionalText "revision" node
                  Evaluator = optionalText "evaluator" node }
        | _ -> None

    /// A ledger entry with its attribution beside it.
    let attributedEntry (e: StepEntry) (a: EntryAttribution) : JsonNode =
        let node = entry e
        node["attribution"] <- attribution a
        node

    // ---- repository execution policy (ros.json `execution`) ----

    /// Reads `ros.json` `execution` (PRX-EXEC-010/040, PRX-SEC-013). An
    /// absent section is the empty policy; a malformed one is an error.
    let readPolicy (section: JsonNode option) : Result<ExecutionPolicy, string> =
        let roleKeyed name (node: JsonNode) =
            match member' name node with
            | Some(:? JsonObject as o) ->
                o
                |> Seq.map (fun kv ->
                    match ExecutionRole.tryParse kv.Key, Option.ofObj kv.Value with
                    | Some role, Some v -> Ok(role, v)
                    | None, _ -> Error $"execution.{name}: unknown role '{kv.Key}'"
                    | _, None -> Error $"execution.{name}.{kv.Key} is empty")
                |> Seq.toList
                |> traverse id
            | Some _ -> Error $"execution.{name} must be an object keyed by role"
            | None -> Ok []

        let strings (n: JsonNode) name =
            items name n |> List.choose (fun x -> match x with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None)

        match section with
        | None -> Ok ExecutionPolicy.empty
        | Some node ->
            let launchers =
                roleKeyed "launchers" node
                |> Result.bind (
                    traverse (fun (role, l) ->
                        text "command" l
                        |> Result.mapError (fun e -> $"execution.launchers.{ExecutionRole.toWire role}: {e}")
                        |> Result.map (fun command ->
                            role,
                            { Id = optionalText "id" l |> Option.defaultValue (ExecutionRole.toWire role)
                              Command = command
                              ContainmentEvidence = optionalText "containmentEvidence" l }))
                )

            let worktree =
                match member' "worktree" node with
                | Some w ->
                    strings w "required"
                    |> traverse (fun r -> ExecutionRole.tryParse r |> Option.map Ok |> Option.defaultValue (Error $"execution.worktree.required: unknown role '{r}'"))
                | None -> Ok []

            let containment =
                roleKeyed "containment" node
                |> Result.bind (
                    traverse (fun (role, c) ->
                        let required = strings c "require"

                        match required |> List.tryFind (fun d -> not (List.contains d ContainmentProfile.dimensions)) with
                        | Some d -> Error $"execution.containment.{ExecutionRole.toWire role}.require: unknown dimension '{d}'"
                        | None -> Ok(role, required))
                )

            both (both launchers worktree) containment
            |> Result.map (fun ((l, w), c) ->
                { Launchers = Map.ofList l
                  WorktreeRequired = Set.ofList w
                  RequiredRestrictions = Map.ofList c })

    // ---- the snapshot every presentation reads ----

    let private stepStatus (s: StepStatus) =
        match s with
        | StepStatus.NotStarted -> "not-started"
        | StepStatus.Satisfied -> "match"
        | StepStatus.Mismatched -> "mismatch"
        | StepStatus.EffectUnknown -> "indeterminate"
        | StepStatus.ReconciledNotOccurred -> "reconciled-not-occurred"
        | StepStatus.ReconciledOccurred -> "reconciled-occurred"

    /// `execution show --json`: the envelope plus steps (with receipt state
    /// and who observed them), scope effects, verification, divergence and
    /// the legal actions. The local control plane serves exactly this.
    let snapshot (s: ExecutionSnapshot) : JsonNode =
        let node = envelope s.Envelope

        node["steps"] <-
            arr (
                s.Observation.Steps
                |> List.map (fun v ->
                    obj
                        [ "stepId", str v.StepId
                          "sequence", JsonValue.Create v.Sequence
                          "name", str v.Name
                          "attempts", JsonValue.Create v.Attempts
                          "status", str (stepStatus v.Status)
                          "expected", expected v.Expected
                          "attributions",
                          arr (s.Attributions |> List.filter (fun (step, _) -> step = v.StepId) |> List.map (snd >> attribution)) ])
            )

        node["scopeEffects"] <- arr (s.Observation.Effects |> List.map scopeEffect)
        node["verification"] <- (s.Observation.Verification |> Option.map verification |> Option.toObj)
        node["divergence"] <- arr (s.Observation.Divergence |> List.map str)
        node["launcher"] <- (s.Observation.Launcher |> Option.map (fun l -> obj [ "id", str l.Id; "command", str l.Command ]) |> Option.toObj)
        node["legalActions"] <- legalActions s.LegalActions

        // The verdict completion rests on, and the execution that recorded
        // it; present only when a declared evaluator has one.
        match LegalActions.countedVerdict s.Envelope s.Observation with
        | None -> ()
        | Some(execution, verdict) ->
            let counted = ledgerVerdict verdict :?> JsonObject
            counted.Remove "entry" |> ignore
            counted["execution"] <- str execution
            node["completionVerdict"] <- counted

        // Present only when there is something to warn about.
        match ExecutionWarnings.protection s.Envelope with
        | [] -> ()
        | warnings -> node["warnings"] <- arr (warnings |> List.map str)

        node
