namespace Praxis.Tests

open System
open System.IO
open System.Text.Json.Nodes
open Microsoft.FSharp.Reflection
open Praxis.Cli
open Praxis.Contracts.Execution
open Praxis.Domain.Execution
open Praxis.Domain.Provenance
open Praxis.Infrastructure.Execution

/// An execution that declares an evaluator completes only with a current
/// passing verdict, in every route; the names given to `--human-only` are
/// names Praxis knows; an evaluator reference protects its file however it is
/// written.
module CompletionVerdictTests =
    let internal ok r =
        match r with
        | Ok v -> v
        | Error e -> failwith $"expected Ok, got %A{e}"

    let internal contains (part: string) (text: string) = Assert.isTrue (text.Contains part) $"expected '{part}' in: {text}"
    let internal lacks (part: string) (text: string) = Assert.isTrue (not (text.Contains part)) $"did not expect '{part}' in: {text}"

    // ------------------------------------------------------------- domain

    let private t0 = DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero)
    let private closure = [ { Kind = "gate-code"; Reference = "tests/gate.sh"; Digest = "sha256:aa" } ]
    let private evaluator = EvaluatorIdentity.create closure |> ok
    let private actor: ExecutionActor = { Id = "actor"; Kind = "agent"; Provider = None; Model = None; Runtime = None }

    let private envelope role identity command =
        ExecutionEnvelope.create "EXE-1" "o/r:WI-1" actor (RoleAuthority.defaultFor role) "abc" MutationBoundary.empty identity t0
        |> ok
        |> fun e -> { e with EvaluatorCommand = command }

    let private judged = envelope ExecutionRole.Implementation (Some evaluator) (Some "sh tests/gate.sh")
    let private passed = EvaluationOutcome.judge evaluator (Ok evaluator) true ""
    let private failed = EvaluationOutcome.judge evaluator (Ok evaluator) false "exit code 1"

    let private verdict outcome candidate =
        { Outcome = outcome; Command = "sh tests/gate.sh"; Candidate = candidate; ExitCode = Some 0; ActorId = "actor"; ActorKind = "agent"; Evidence = []; At = t0 }

    let private at head verification = { ExecutionObservation.empty with Head = head; Verification = verification }

    let private completion envelope observed =
        LegalActions.evaluate envelope observed "human" |> List.find (fun a -> a.Transition = "execution.complete")

    let private reasons envelope observed = (completion envelope observed).Reasons |> String.concat " | "

    /// The completion rule for receipts and verdicts as it was before a
    /// verdict became obligatory, kept to compare executions without an
    /// evaluator.
    let private formerBlockers (envelope: ExecutionEnvelope) (observed: ExecutionObservation) =
        let short (sha: string) = if sha.Length > 12 then sha.Substring(0, 12) else sha

        [ if observed.Steps |> List.exists (fun s -> s.Status <> StepStatus.Satisfied) then
              yield "not every step receipt matches"
          if observed.Steps |> List.exists (fun s -> s.Status = StepStatus.EffectUnknown) then
              yield "unknown effects require reconciliation"
          if not observed.Effects.IsEmpty then
              yield "out-of-boundary mutations are unresolved"
          match envelope.Evaluator, observed.Verification with
          | Some current, Some v when not (EvaluationOutcome.isCurrent current v.Outcome) -> yield "verification is stale or its evaluator changed"
          | Some _, Some { Outcome = EvaluationOutcome.Failed(_, reason) } -> yield "verification failed: " + reason
          | _ -> ()
          match observed.Verification |> Option.bind _.Candidate, observed.Head with
          | Some judged, Some head when judged <> head -> yield $"verification judged candidate {short judged}, not the workspace HEAD {short head}; evaluate again"
          | _ -> () ]

    let private step status =
        { StepId = "s"; Sequence = 1; Name = "s"; DependsOn = []; Expected = ExpectedReceipt.CommandSucceeded "true"; RetrySafe = None; Attempts = 1; Status = status; Entries = [] }

    /// Every combination of what an observation can hold for the rule.
    let private observations =
        [ for steps in [ []; [ step StepStatus.Satisfied ]; [ step StepStatus.Mismatched ]; [ step StepStatus.EffectUnknown ] ] do
              for effects in [ []; [ { Resource = "README.md"; Classification = MutationClass.Outside; Explanation = None } ] ] do
                  for head in [ None; Some "head"; Some "other" ] do
                      for verification in [ None; Some(verdict passed (Some "head")); Some(verdict passed None); Some(verdict failed (Some "head")); Some(verdict (EvaluationOutcome.EvaluatorUnavailable "gone") None) ] do
                          for uncommitted in [ false; true ] do
                              for divergence in [ []; [ "moved" ] ] do
                                  yield
                                      { ExecutionObservation.empty with
                                          Steps = steps; Effects = effects; Head = head; Verification = verification; Uncommitted = uncommitted; Divergence = divergence } ]

    let domain =
        [ { Name = "completion verdict: a declared evaluator without a verdict refuses completion and says which command records one"
            Run =
              fun () ->
                  let refused = completion judged (at (Some "head") None)
                  Assert.isTrue (not refused.Available) "completion without a verdict must be refused"
                  let text = String.concat " | " refused.Reasons
                  contains "no verdict is recorded" text
                  contains "praxis execution evaluate EXE-1" text
                  // A human may not wave the verdict through either: `completion` asks as a human.
                  Assert.isTrue ((completion judged (at (Some "head") (Some(verdict passed (Some "head"))))).Available) "a current pass completes" }
          { Name = "completion verdict: an execution that can never be evaluated says to abandon it and start again"
            Run =
              fun () ->
                  let noCommand = reasons (envelope ExecutionRole.Implementation (Some evaluator) None) (at (Some "head") None)
                  contains "no evaluator command" noCommand
                  contains "praxis execution transition EXE-1 --action abandon --reason TEXT" noCommand
                  contains "--evaluator-command CMD" noCommand
                  lacks "praxis execution evaluate EXE-1" noCommand
                  let review = reasons (envelope ExecutionRole.Review (Some evaluator) (Some "sh tests/gate.sh")) (at (Some "head") None)
                  contains "role review may not invoke the evaluator" review
                  contains "--action abandon" review
                  lacks "praxis execution evaluate EXE-1" review }
          { Name = "completion verdict: a pass that names no commit, or cannot be compared with HEAD, does not complete"
            Run =
              fun () ->
                  let unnamed = reasons judged (at (Some "head") (Some(verdict passed None)))
                  contains "does not name the commit it judged" unnamed
                  contains "praxis execution evaluate EXE-1" unnamed
                  contains "HEAD cannot be read" (reasons judged (at None (Some(verdict passed (Some "head")))))
                  contains "verification judged candidate old, not the workspace HEAD head; evaluate again" (reasons judged (at (Some "head") (Some(verdict passed (Some "old"))))) }
          { Name = "completion verdict: failed, changed and unavailable evaluators refuse completion with what to do next"
            Run =
              fun () ->
                  let failure = reasons judged (at (Some "head") (Some(verdict failed (Some "head"))))
                  contains "verification failed: exit code 1" failure
                  contains "praxis execution evaluate EXE-1" failure
                  let changed = EvaluatorIdentity.create [ { closure.Head with Digest = "sha256:bb" } ]
                  let stale = reasons judged (at (Some "head") (Some(verdict (EvaluationOutcome.judge evaluator changed true "") (Some "head"))))
                  contains "verification is stale or its evaluator changed" stale
                  contains "--action abandon" stale
                  let gone = reasons judged (at (Some "head") (Some(verdict (EvaluationOutcome.EvaluatorUnavailable "gone") (Some "head"))))
                  contains "praxis execution evaluate EXE-1" gone }
          { Name = "completion verdict: without an evaluator every completion answer is exactly the former one"
            Run =
              fun () ->
                  let plain = envelope ExecutionRole.Implementation None None
                  Assert.equal 480 observations.Length

                  for observed in observations do
                      let former = formerBlockers plain observed
                      Assert.equal former (LegalActions.receiptBlockers plain observed)

                      let uncommitted = [ if observed.Uncommitted then "the workspace has uncommitted changes; commit them so the candidate revision captures the execution's output" ]
                      Assert.equal (former @ uncommitted @ observed.Divergence) (completion plain observed).Reasons }
          { Name = "completion verdict: with an evaluator nothing that was refused before is accepted now"
            Run =
              fun () ->
                  for observed in observations do
                      let now = LegalActions.receiptBlockers judged observed
                      if not (formerBlockers judged observed).IsEmpty then Assert.isTrue (not now.IsEmpty) $"accepted now: %A{observed}"
                      let current = observed.Verification = Some(verdict passed (Some "head")) && observed.Head = Some "head"
                      if not current then Assert.isTrue (not now.IsEmpty) $"completed without a current pass: %A{observed}" }
          { Name = "transition names: one list holds every name the legal actions can offer, and every Ordo transition"
            Run =
              fun () ->
                  let offered =
                      [ for state in [ ExecutionState.Active; ExecutionState.Blocked "x"; ExecutionState.Completed ] do
                            for steps in
                                [ [ { step StepStatus.NotStarted with Attempts = 0 } ]
                                  [ step StepStatus.ReconciledNotOccurred ]
                                  [ step StepStatus.EffectUnknown ]
                                  [ step StepStatus.Mismatched ] ] do
                                let e =
                                    { judged with
                                        State = state
                                        Workspace = Some { Id = "w"; Branch = None; Path = Some "../w"; Mechanism = "git-worktree" } }

                                let observed =
                                    { ExecutionObservation.empty with
                                        Steps = steps
                                        Effects = [ { Resource = "README.md"; Classification = MutationClass.Outside; Explanation = None } ]
                                        Divergence = [ "moved" ] }

                                yield! LegalActions.evaluate e observed "human" |> List.map _.Transition ]
                      |> Set.ofList

                  Assert.equal [] (offered |> Set.toList |> TransitionNames.unknown)
                  Assert.equal [] (Set.toList (Set.ofList [ "step.declare"; "execution.evaluate"; "execution.launch"; "execution.complete"; "execution.rebind"; "workspace.cleanup" ] - offered))
                  // The pinned Ordo has one name per legal action; the rest are Praxis's own.
                  Assert.equal (FSharpType.GetUnionCases typeof<Ordo.Core.Execution.LegalActionKind>).Length TransitionNames.ordo.Length
                  Assert.equal (TransitionNames.ordo @ TransitionNames.praxis) TransitionNames.all
                  Assert.equal TransitionNames.all.Length (Set.ofList TransitionNames.all).Count }
          { Name = "transition names: an unknown name is refused with the name probably meant and the whole list"
            Run =
              fun () ->
                  Assert.equal [ "complete" ] (TransitionNames.unknown [ "execution.complete"; "complete"; "complete" ])
                  let refusal = TransitionNames.refusal [ "complete" ]
                  contains "'complete'" refusal
                  contains "did you mean 'execution.complete'?" refusal
                  for name in TransitionNames.all do contains name refusal
                  contains "did you mean 'execution.complete'?" (TransitionNames.refusal [ "work.complete" ])
                  contains "did you mean 'execution.complete'?" (TransitionNames.refusal [ " Execution.Complete" ])
                  lacks "did you mean" (TransitionNames.refusal [ "deploy" ]) }
          { Name = "evaluator protection: a reference written another way still names the protected file, in stored executions too"
            Run =
              fun () ->
                  for written in [ "./tests/gate.sh"; "tests//gate.sh"; "tests/../tests/gate.sh"; "tests\\gate.sh" ] do
                      let stored =
                          { Scopes = [ "feature:a" ]
                            Projections = [ { Scope = "feature:a"; Patterns = [ "tests/**" ] } ]
                            EvaluatorReferences = [ written ] }

                      Assert.equal MutationClass.EvaluatorAuthority (MutationBoundary.classify stored "tests/gate.sh")
                      Assert.equal (MutationClass.Within "feature:a") (MutationBoundary.classify stored "tests/other.sh")
                      let identity = EvaluatorIdentity.create [ { closure.Head with Reference = written } ] |> ok

                      match ExecutionEnvelope.create "EXE-1" "o/r:WI-1" actor (RoleAuthority.defaultFor ExecutionRole.Implementation) "abc" { stored with EvaluatorReferences = [] } (Some identity) t0 with
                      | Error e -> contains "admits evaluator inputs" e
                      | Ok _ -> failwith $"a boundary admitting {written} was accepted"

                      let widened =
                          MutationBoundary.expand
                              { ExpansionId = "X"; Scopes = []; Projections = [ { Scope = "feature:a"; Patterns = [ "tests/*.sh" ] } ]; Justification = "j"; AuthorizedBy = "a" }
                              { stored with Projections = [] }

                      Assert.isTrue (Result.isError widened) $"an expansion reached {written}" } ]

    // --------------------------------------------------------------- CLI

    let internal git = GitFixture.git

    let internal withRoot (test: string -> unit) =
        let dir = GitFixture.temporaryDirectory "completion-verdict"

        try
            git dir [ "init"; "-q"; "-b"; "main" ] |> ignore
            GitFixture.configureIdentity dir
            git dir [ "remote"; "add"; "origin"; "https://github.com/echelon-foundry/example.git" ] |> ignore
            GitFixture.write dir "src/a.txt" "a"
            GitFixture.write dir "tests/gate.sh" "exit 0\n"
            GitFixture.commitAll dir "baseline" |> ignore
            test dir
        finally
            GitFixture.cleanup dir

    let private agent: Actor =
        { Kind = ActorKind.Agent; Id = "anthropic/claude-code"; Provider = Some "anthropic"; Model = None; Runtime = Some "claude-code" }

    /// Exit code, standard output and standard error, kept apart.
    let internal run root args =
        let previous, previousError = Console.Out, Console.Error
        use sink = new StringWriter()
        use errors = new StringWriter()
        Console.SetOut sink
        Console.SetError errors

        try
            let code = ExecutionCommands.run root agent args
            code, sink.ToString(), errors.ToString()
        finally
            Console.SetOut previous
            Console.SetError previousError

    let internal startWith root (args: string list) =
        let code, out, error = run root ([ "start"; "--work-item"; "WI-1"; "--json" ] @ args)
        Assert.isTrue (code = 0) $"start failed: {error}"
        let node = JsonNode.Parse out
        node["executionId"].GetValue<string>(), node, error

    let internal gate = [ "--role"; "implementation"; "--evaluator"; "gate-code=tests/gate.sh" ]
    let internal gated = gate @ [ "--evaluator-command"; "sh tests/gate.sh" ]
    let internal complete root id = run root [ "transition"; id; "--action"; "complete" ]

    let internal stateOf root id =
        ExecutionStore.loadEnvelope root id |> ok |> _.State

    let private noExecutions root = Assert.isTrue (not (Directory.Exists(Path.Combine(root, ".ros", "executions")))) "a refused start records nothing"

    let cli =
        [ { Name = "completion verdict: execution.complete is refused until the declared evaluator passed on the current commit"
            Run =
              fun () ->
                  withRoot (fun root ->
                      let id, _, _ = startWith root gated
                      let code, _, error = complete root id
                      Assert.equal 3 code
                      contains "no verdict is recorded" error
                      contains $"praxis execution evaluate {id}" error
                      Assert.equal ExecutionState.Active (stateOf root id)
                      let code, _, _ = run root [ "evaluate"; id ]
                      Assert.equal 0 code
                      let code, _, error = complete root id
                      Assert.isTrue (code = 0) error
                      Assert.equal ExecutionState.Completed (stateOf root id)) }
          { Name = "completion verdict: without a command the start warns and succeeds, and the refusal's way out works"
            Run =
              fun () ->
                  withRoot (fun root ->
                      let id, _, warning = startWith root gate
                      contains "WARN" warning
                      contains "--evaluator-command" warning
                      let code, _, error = complete root id
                      Assert.equal 3 code
                      contains $"praxis execution transition {id} --action abandon --reason TEXT" error
                      let code, _, error = run root [ "transition"; id; "--action"; "abandon"; "--reason"; "no evaluator command" ]
                      Assert.isTrue (code = 0) error
                      let next, _, quiet = startWith root gated
                      Assert.equal "" quiet
                      Assert.equal 0 (run root [ "evaluate"; next ] |> fun (code, _, _) -> code)
                      Assert.equal 0 (complete root next |> fun (code, _, _) -> code)) }
          { Name = "completion verdict: a role that may not invoke the evaluator is warned at the start"
            Run =
              fun () ->
                  withRoot (fun root ->
                      let _, _, warning = startWith root [ "--role"; "review"; "--evaluator"; "gate-code=tests/gate.sh"; "--evaluator-command"; "sh tests/gate.sh" ]
                      contains "role review may not invoke the evaluator" warning) }
          { Name = "completion verdict: an execution without an evaluator starts silently and completes as before"
            Run =
              fun () ->
                  withRoot (fun root ->
                      let id, _, error = startWith root [ "--role"; "implementation" ]
                      Assert.equal "" error
                      let code, _, error = complete root id
                      Assert.equal 0 code
                      Assert.equal "" error
                      Assert.equal ExecutionState.Completed (stateOf root id)) }
          { Name = "transition names: --human-only and a contract file refuse a name Praxis does not know, and record nothing"
            Run =
              fun () ->
                  withRoot (fun root ->
                      let code, _, error = run root [ "start"; "--work-item"; "WI-1"; "--role"; "implementation"; "--human-only"; "complete" ]
                      Assert.equal 2 code
                      contains "did you mean 'execution.complete'?" error
                      noExecutions root
                      let contract name = $"""{{ "schema": "ordo.execution-contract/1", "role": "implementation", "boundary": {{ "scopes": [], "projections": [], "evaluatorReferences": [] }}, "evaluator": [], "humanOnly": ["{name}"] }}"""
                      GitFixture.write root "contract.json" (contract "execution.completed")
                      let code, _, error = run root [ "start"; "--work-item"; "WI-1"; "--contract"; "contract.json" ]
                      Assert.equal 2 code
                      contains "'execution.completed'" error
                      noExecutions root

                      for name in TransitionNames.all do
                          let _, node, error = startWith root [ "--role"; "implementation"; "--human-only"; name ]
                          Assert.equal name (node["humanOnlyTransitions"].[0].GetValue<string>())
                          Assert.equal "" error) }
          { Name = "transition names: a stored execution with a wrong name stays readable and usable, and warns that the name protects nothing"
            Run =
              fun () ->
                  withRoot (fun root ->
                      let id, _, _ = startWith root [ "--role"; "implementation" ]
                      let clean = run root [ "show"; id; "--json" ]
                      let stored = ExecutionStore.loadEnvelope root id |> ok
                      ExecutionStore.saveEnvelope root { stored with HumanOnlyTransitions = [ "complete" ] }

                      for args in [ [ "show"; id ]; [ "show"; id; "--json" ]; [ "actions"; id ]; [ "actions"; id; "--json" ] ] do
                          let code, out, warning = run root args
                          Assert.equal 0 code
                          contains "WARN" warning
                          contains "'complete'" warning
                          contains "protects nothing" warning
                          if List.contains "--json" args then JsonNode.Parse out |> ignore

                      let _, out, _ = run root [ "show"; id; "--json" ]
                      Assert.equal 1 ((JsonNode.Parse out).["warnings"].AsArray().Count)
                      contains "protects nothing" (WebExecutions.renderExecution (JsonNode.Parse out) [])
                      let _, plain, quiet = clean
                      Assert.equal "" quiet
                      Assert.isTrue (isNull (JsonNode.Parse plain).["warnings"]) "no warnings member without a warning"
                      let code, _, warning = complete root id
                      Assert.equal 0 code
                      contains "protects nothing" warning) }
          { Name = "evaluator protection: ./tests/gate.sh, an absolute path and a detour are stored as the file they name and cannot be made writable"
            Run =
              fun () ->
                  withRoot (fun root ->
                      let written = [ "./tests/gate.sh"; "tests//gate.sh"; "src/../tests/gate.sh"; Path.Combine(root, "tests", "gate.sh") ]

                      for reference in written do
                          let declared = [ "--role"; "implementation"; "--evaluator"; $"gate-code={reference}"; "--evaluator-command"; "sh tests/gate.sh" ]
                          let code, _, error = run root ([ "start"; "--work-item"; "WI-1"; "--scope"; "feature:a"; "--allow"; "feature:a=tests/**" ] @ declared)
                          Assert.isTrue (code <> 0) $"a boundary admitting {reference} was accepted"
                          contains "admits evaluator inputs" error
                          let _, node, _ = startWith root declared
                          Assert.equal "tests/gate.sh" (node["evaluator"].["inputs"].[0].["reference"].GetValue<string>())) } ]

    // ------------------------------------------- work complete and fallback

    let internal agentA = PraxisCli.agent "example/agent-a" "example" "agent-a" "session-a"

    let internal withClone (test: string -> unit) =
        let parent = GitFixture.temporaryDirectory "completion-verdict-work"

        try
            let _, clone = PraxisCli.installedRepository parent "clone-a"
            GitFixture.write clone "tests/gate.sh" "exit 0\n"
            PraxisCli.pushAll clone "gate" |> ignore
            test clone
        finally
            GitFixture.cleanup parent

    let internal explicit' clone item args =
        let started = PraxisCli.run clone (Some agentA) ([ "execution"; "start"; "--work-item"; item; "--json" ] @ args) |> PraxisCli.ok
        PraxisCli.text started.Json["executionId"]

    let internal semanticState clone item =
        let view = PraxisCli.run clone None [ "work"; "context"; item ] |> PraxisCli.ok
        PraxisCli.text view.Json["workItems"].[0].["semanticState"]

    /// A runtime-free envelope that starts and completes an item on HEAD.
    let internal writeFallback clone item =
        let head = git clone [ "rev-parse"; "HEAD" ]
        let relative = $".praxis/outbox/events/tx-{item}.json"

        GitFixture.write
            clone
            relative
            $"""{{"schemaVersion":"1.0","transactionId":"tx-{item}","workItem":"{item}","branch":"{item}","baseCommit":"{head}",
"agent":{{"kind":"agent","id":"provider/runtime","provider":"provider","model":"unknown","runtime":"runtime"}},
"timeline":[{{"sequence":1,"timestamp":"2026-09-27T18:00:00Z","action":"start"}},{{"sequence":2,"timestamp":"2026-09-27T19:00:00Z","action":"complete"}}],
"requests":[{{"type":"work.start","occurredAt":"2026-09-27T18:00:00Z","workType":"feature"}},
{{"type":"work.complete","occurredAt":"2026-09-27T19:00:00Z","evidence":[{{"type":"implementation","path":"tests/gate.sh"}},{{"type":"tests","path":"README.md"}}]}}]}}"""

        Path.Combine(clone, relative)

    let work =
        [ { Name = "completion verdict: work complete is refused until the item's open evaluator execution has a current pass"
            Run =
              fun () ->
                  withClone (fun clone ->
                      let who = Some agentA
                      PraxisCli.run clone who [ "work"; "start"; "--id"; "FEAT-1"; "--type"; "feature"; "--occurred-at"; PraxisCli.now () ] |> PraxisCli.ok |> ignore
                      let id = explicit' clone "FEAT-1" (gated @ [ "--scope"; "feature:a"; "--allow"; "feature:a=src/**" ])
                      GitFixture.write clone "src/feature.txt" "feature\n"
                      PraxisCli.pushAll clone "feature" |> ignore
                      PraxisCli.run clone who [ "work"; "checkpoint"; "--id"; "FEAT-1"; "--occurred-at"; PraxisCli.now (); "--summary"; "done"; "--next-action"; "complete" ] |> PraxisCli.ok |> ignore

                      let complete () =
                          PraxisCli.run clone who [ "work"; "complete"; "--id"; "FEAT-1"; "--occurred-at"; PraxisCli.now (); "--evidence"; "implementation=src/feature.txt"; "--evidence"; "tests=README.md" ]

                      let refused = complete ()
                      Assert.equal 3 refused.ExitCode
                      contains id refused.Error
                      contains "no verdict is recorded" refused.Error
                      Assert.equal "active" (semanticState clone "FEAT-1")

                      // An execution policy Praxis cannot read hides the verdict; that must not count as one.
                      let policy = Path.Combine(clone, "ros.json")
                      let kept = File.ReadAllText policy
                      let broken = JsonNode.Parse kept
                      broken["execution"] <- JsonNode.Parse """{"launchers":{"wizard":{"command":"x"}}}"""
                      File.WriteAllText(policy, broken.ToJsonString())
                      let hidden = complete ()
                      Assert.equal 3 hidden.ExitCode
                      contains "cannot be checked" hidden.Error
                      File.WriteAllText(policy, kept)

                      PraxisCli.run clone who [ "execution"; "evaluate"; id ] |> PraxisCli.ok |> ignore
                      complete () |> PraxisCli.ok |> ignore
                      Assert.equal "complete" (semanticState clone "FEAT-1")) }
          { Name = "completion verdict: fallback reconciliation cannot complete work past an evaluator without a verdict"
            Run =
              fun () ->
                  withClone (fun clone ->
                      git clone [ "switch"; "-q"; "-c"; "FB-1" ] |> ignore
                      let id = explicit' clone "FB-1" gated
                      let head = git clone [ "rev-parse"; "HEAD" ]
                      let path = writeFallback clone "FB-1"
                      let refused = PraxisCli.run clone None [ "reconcile"; "--envelope"; path ]
                      Assert.equal 2 refused.ExitCode
                      contains "execution-verdict-required" refused.Error
                      contains id refused.Error
                      Assert.equal head (git clone [ "rev-parse"; "HEAD" ])
                      Assert.isTrue (File.Exists path) "the rejected envelope is kept for a retry"

                      // The same envelope applies once the verdict exists.
                      PraxisCli.run clone (Some agentA) [ "execution"; "evaluate"; id ] |> PraxisCli.ok |> ignore
                      PraxisCli.run clone None [ "reconcile"; "--envelope"; path ] |> PraxisCli.ok |> ignore
                      Assert.equal "complete" (semanticState clone "FB-1")) } ]

    let tests = domain @ cli @ work
