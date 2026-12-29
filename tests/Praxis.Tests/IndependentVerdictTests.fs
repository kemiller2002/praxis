namespace Praxis.Tests

open System
open System.IO
open System.Text.Json.Nodes
open Praxis.Domain.Execution
open Praxis.Infrastructure.Execution

/// Which verdict supports a completion: the newest one on the candidate
/// commit from any execution of the same work item, by the same evaluator and
/// command, whoever recorded it (PRX-EXEC-004, PRX-VER-013).
[<RequireQualifiedAccess>]
module IndependentVerdictTests =
    open CompletionVerdictTests

    let private t name test = { Name = "independent verdict: " + name; Run = fun () -> withRoot test }

    let private closure = [ "--evaluator"; "gate-code=tests/gate.sh" ]
    /// Passes unless the flag exists; `.ros/` never counts as uncommitted work.
    let private flagged = "test ! -e .ros/flag"
    let private flag root = Path.Combine(root, ".ros", "flag")
    let private failing root = File.WriteAllText(flag root, "")
    let private passing root = File.Delete(flag root)

    let private start root args = startWith root args |> fun (id, _, _) -> id
    let private implementer root = start root ([ "--role"; "implementation" ] @ closure)
    let private verifierOf command root = start root ([ "--role"; "verification"; "--evaluator-command"; command ] @ closure)
    let private verifier root = verifierOf flagged root

    let private evaluate expected root id =
        let code, _, error = run root [ "evaluate"; id ]
        Assert.isTrue (code = expected) $"evaluate {id} exited {code}: {error}"

    let private refused root id =
        let code, _, error = complete root id
        Assert.isTrue (code = 3) $"completion exited {code}, not 3: {error}"
        error

    let private completes root id =
        let code, _, error = complete root id
        Assert.isTrue (code = 0) $"completion was refused: {error}"

    let private abandon root id = Assert.equal 0 (run root [ "transition"; id; "--action"; "abandon"; "--reason"; "wrong set-up" ] |> fun (code, _, _) -> code)
    let private ledger root id = Path.Combine(root, ".ros", "executions", id, "events.jsonl")

    /// Rewrite the last verification line of a ledger.
    let private rewrite root id (change: JsonObject -> unit) =
        let lines = File.ReadAllLines(ledger root id)
        let index = lines |> Array.findIndexBack (fun line -> line.Contains "\"entry\":\"verification\"")
        let node = JsonNode.Parse(lines[index]) :?> JsonObject
        change node
        lines[index] <- node.ToJsonString()
        File.WriteAllLines(ledger root id, lines)

    let private last root id = File.ReadAllLines(ledger root id) |> Array.last |> JsonNode.Parse

    let private commit root =
        GitFixture.write root "src/a.txt" (Guid.NewGuid().ToString())
        git root [ "add"; "src/a.txt" ] |> ignore
        git root [ "commit"; "-q"; "-m"; "more work" ] |> ignore

    let rule =
        [ t "a separate verification execution's pass on the same commit completes the implementer, and both views name it" (fun root ->
              let work, check = implementer root, verifier root
              let offer = refused root work
              contains "--role verification" offer
              Assert.isTrue (offer.IndexOf "--role verification" < offer.IndexOf "--action abandon") "a separate verification comes first, abandoning last"
              evaluate 0 root check
              completes root check
              let _, shown, _ = run root [ "show"; work; "--json" ]
              let counted = (JsonNode.Parse shown).["completionVerdict"]
              Assert.equal check (counted["execution"].GetValue<string>())
              Assert.equal "passed" (counted["outcome"].GetValue<string>())
              Assert.equal (git root [ "rev-parse"; "HEAD" ]) (counted["candidate"].GetValue<string>())
              contains check (Praxis.Cli.WebExecutions.renderExecution (JsonNode.Parse shown) [])
              let _, text, _ = run root [ "show"; work ]
              contains check text
              completes root work
              Assert.equal check ((last root work).["verdictExecution"].GetValue<string>()))
          t "a newer failure outweighs an older pass, also when its execution was abandoned, and a newer pass outweighs the failure" (fun root ->
              let work, first, second = implementer root, verifier root, verifier root
              evaluate 0 root first
              failing root
              evaluate 3 root second
              let error = refused root work
              contains "verification failed: exit code 1" error
              contains second error
              abandon root second
              contains second (refused root work)
              passing root
              evaluate 0 root first
              completes root work)
          t "a verdict from another item, command, evaluator or commit does not count" (fun root ->
              let work = start root ([ "--role"; "implementation"; "--scope"; "feature:a"; "--allow"; "feature:a=src/**"; "--evaluator-command"; flagged ] @ closure)
              let elsewhere = verifier root
              // The same execution under another item: the pass is recorded, but not for this work.
              ExecutionStore.loadEnvelope root elsewhere |> ok |> fun e -> ExecutionStore.saveEnvelope root { e with WorkItem = e.WorkItem.Replace("WI-1", "WI-2") }
              evaluate 0 root elsewhere
              contains "no verdict is recorded" (refused root work)
              evaluate 0 root (verifierOf "true" root)
              contains "no verdict is recorded" (refused root work)
              evaluate 0 root (start root ([ "--role"; "verification"; "--evaluator-command"; flagged; "--evaluator"; "configuration=src/a.txt" ] @ closure))
              contains "no verdict is recorded" (refused root work)
              let same = verifier root
              evaluate 0 root same
              commit root
              contains "evaluate again" (refused root work)
              evaluate 0 root same
              completes root work)
          t "an execution without its own command accepts the item's verdict by the same evaluator, whatever command ran it" (fun root ->
              let work = implementer root
              evaluate 0 root (verifierOf "true" root)
              completes root work)
          t "the pass of an abandoned execution, or of a role that may not evaluate, does not count" (fun root ->
              let work, dropped, review = implementer root, verifier root, verifier root
              evaluate 0 root dropped
              abandon root dropped
              let error = refused root work
              contains dropped error
              contains "abandoned" error
              evaluate 0 root review
              ExecutionStore.loadEnvelope root review |> ok |> fun e -> ExecutionStore.saveEnvelope root { e with Authority = RoleAuthority.defaultFor ExecutionRole.Review }
              refused root work |> ignore)
          t "newest is the recorded order, not the time, and a tie goes to the verdict that does not pass" (fun root ->
              let work, first, second = implementer root, verifier root, verifier root
              evaluate 0 root first
              failing root
              evaluate 3 root second
              passing root
              rewrite root second (fun node -> node["at"] <- JsonValue.Create "2001-01-01T00:00:00Z")
              contains second (refused root work)
              let order = (last root first).["sequence"].GetValue<int64>()
              Assert.isTrue ((last root second).["sequence"].GetValue<int64>() > order) "the order is recorded"
              rewrite root second (fun node -> node["sequence"] <- JsonValue.Create order)
              contains second (refused root work))
          t "verdicts recorded before the order was kept are compared by the recorded host time, older than any numbered one" (fun root ->
              let work, first, second = implementer root, verifier root, verifier root
              evaluate 0 root first
              failing root
              evaluate 3 root second
              passing root
              let old at (node: JsonObject) =
                  node.Remove "sequence" |> ignore
                  node["at"] <- JsonValue.Create(at: string)
              rewrite root first (old "2026-01-01T00:00:00Z")
              rewrite root second (old "2026-01-01T00:00:00Z")
              contains second (refused root work)
              rewrite root second (old "2026-01-02T00:00:00Z")
              contains second (refused root work)
              rewrite root second (old "2025-12-31T00:00:00Z")
              completes root work)
          t "a record that cannot be read does not hide a newer failure, and a readable newer pass settles it" (fun root ->
              let work, first, second = implementer root, verifier root, verifier root
              evaluate 0 root first
              failing root
              evaluate 3 root second
              passing root
              let envelope = Path.Combine(root, ".ros", "executions", second, "envelope.json")
              let keptEnvelope, keptLedger = File.ReadAllText envelope, File.ReadAllText(ledger root second)

              for damaged in [ "{}"; "not json" ] do
                  File.WriteAllText(envelope, damaged)
                  contains second (refused root work)

              File.WriteAllText(envelope, keptEnvelope)
              File.WriteAllText(ledger root second, "not json\n")
              let unread = refused root work
              contains second unread
              contains "cannot be read" unread
              File.WriteAllText(ledger root second, keptLedger)
              File.WriteAllText(envelope, "{}")
              evaluate 0 root first
              completes root work)
          t "an unreadable record does not touch an execution that declares no evaluator" (fun root ->
              let work, other = start root [ "--role"; "implementation" ], start root [ "--role"; "review" ]
              File.WriteAllText(Path.Combine(root, ".ros", "executions", other, "envelope.json"), "{}")
              File.WriteAllText(ledger root other, "not json\n")
              completes root work
              Assert.isTrue (isNull (last root work).["verdictExecution"]) "no evaluator, no verdict recorded")
          t "the start warning offers a separate verification first" (fun root ->
              let _, _, warning = startWith root ([ "--role"; "implementation" ] @ closure)
              contains "--role verification" warning
              lacks "can never" warning)
          t "an evaluator file Git ignores, given by its absolute path, still judges a worktree and stays protected" (fun root ->
              GitFixture.write root ".gitignore" "tests/private.sh\n"
              GitFixture.commitAll root "ignore the private gate" |> ignore
              GitFixture.write root "tests/private.sh" "exit 0\n"
              let gate = Path.Combine(root, "tests", "private.sh")
              let declared = [ "--role"; "implementation"; "--worktree"; "--evaluator"; $"gate-code={gate}"; "--evaluator-command"; $"sh {gate}" ]
              let id = start root declared
              evaluate 0 root id
              completes root id
              let code, _, error = run root ([ "start"; "--work-item"; "WI-1"; "--scope"; "feature:a"; "--allow"; "feature:a=tests/**" ] @ declared)
              Assert.isTrue (code <> 0) "a boundary admitting the ignored evaluator was accepted"
              contains "admits evaluator inputs" error) ]

    // ------------------------------------------- the routes that complete work

    let private member' clone item =
        let work = explicit' clone item ([ "--role"; "implementation" ] @ closure)
        let check = explicit' clone item ([ "--role"; "verification"; "--evaluator-command"; "sh tests/gate.sh" ] @ closure)
        work, check

    let private evaluated clone id = PraxisCli.run clone (Some agentA) [ "execution"; "evaluate"; id ] |> PraxisCli.ok |> ignore

    let routes =
        [ { Name = "independent verdict: work complete accepts the separate verification execution's pass"
            Run =
              fun () ->
                  withClone (fun clone ->
                      let who = Some agentA
                      PraxisCli.run clone who [ "work"; "start"; "--id"; "FEAT-1"; "--type"; "feature"; "--occurred-at"; PraxisCli.now () ] |> PraxisCli.ok |> ignore
                      GitFixture.write clone "src/feature.txt" "feature\n"
                      PraxisCli.pushAll clone "feature" |> ignore
                      let _, check = member' clone "FEAT-1"
                      PraxisCli.run clone who [ "work"; "checkpoint"; "--id"; "FEAT-1"; "--occurred-at"; PraxisCli.now (); "--summary"; "done"; "--next-action"; "complete" ] |> PraxisCli.ok |> ignore

                      let complete () =
                          PraxisCli.run clone who [ "work"; "complete"; "--id"; "FEAT-1"; "--occurred-at"; PraxisCli.now (); "--evidence"; "implementation=src/feature.txt"; "--evidence"; "tests=README.md" ]

                      Assert.equal 3 (complete ()).ExitCode
                      evaluated clone check
                      complete () |> PraxisCli.ok |> ignore
                      Assert.equal "complete" (semanticState clone "FEAT-1")) }
          { Name = "independent verdict: fallback reconciliation accepts the separate verification execution's pass"
            Run =
              fun () ->
                  withClone (fun clone ->
                      git clone [ "switch"; "-q"; "-c"; "FB-1" ] |> ignore
                      let _, check = member' clone "FB-1"
                      let path = writeFallback clone "FB-1"
                      Assert.equal 2 (PraxisCli.run clone None [ "reconcile"; "--envelope"; path ]).ExitCode
                      evaluated clone check
                      PraxisCli.run clone None [ "reconcile"; "--envelope"; path ] |> PraxisCli.ok |> ignore
                      Assert.equal "complete" (semanticState clone "FB-1")) } ]

    // --------------------------------------- where the evaluator is read from

    let private config = closure @ [ "--evaluator"; "configuration=ros.json" ]
    let private judge = [ "--role"; "verification"; "--evaluator-command"; "sh tests/gate.sh" ] @ config
    let private head root = git root [ "rev-parse"; "HEAD" ]

    let private save root path (text: string) =
        GitFixture.write root path text
        git root [ "add"; path ] |> ignore
        git root [ "commit"; "-q"; "-m"; "change " + path ] |> ignore

    let private evaluator root id = (ExecutionStore.loadEnvelope root id |> ok).Evaluator.Value

    let private worktrees root = git root [ "worktree"; "list"; "--porcelain" ] |> fun text -> text.Split('\n') |> Array.filter (fun l -> l.StartsWith("worktree ", StringComparison.Ordinal)) |> Array.length

    let baseline =
        [ t "a verifier started in a worktree on a commit declares the evaluator files of that commit, whatever changed since" (fun root ->
              save root "ros.json" "{}\n"
              let commit = head root
              let work = start root ([ "--role"; "implementation"; "--worktree" ] @ config)
              // Another line of work changes one evaluator file: here the policy
              // that asks for the worktree. Later it removes the other.
              save root "ros.json" """{ "execution": { "worktree": { "required": ["verification"] } } }"""

              let judges flag =
                  let check = start root (judge @ [ "--baseline"; commit ] @ flag)
                  evaluate 0 root check
                  Assert.equal (evaluator root work).Fingerprint (evaluator root check).Fingerprint

              judges [ "--worktree" ]
              judges []
              git root [ "rm"; "-q"; "tests/gate.sh" ] |> ignore
              git root [ "commit"; "-q"; "-m"; "gate moved" ] |> ignore
              judges [ "--worktree" ]
              completes root work)
          t "the digest is of the file as the worktree holds it, also when its conversion changed since" (fun root ->
              GitFixture.write root ".gitattributes" "src/a.txt text eol=crlf\n"
              save root ".gitattributes" "src/a.txt text eol=crlf\n"
              save root "src/a.txt" "one\ntwo\n"
              let commit = head root
              save root ".gitattributes" "# none\n"
              let check = start root [ "--role"; "verification"; "--worktree"; "--baseline"; commit; "--evaluator"; "gate-code=src/a.txt"; "--evaluator-command"; "true" ]
              evaluate 0 root check)
          t "a tracked evaluator file the baseline commit does not hold refuses the start, and leaves nothing behind" (fun root ->
              let before = head root
              save root "tests/later.sh" "exit 0\n"

              for reference in [ "tests/later.sh"; Path.Combine(root, "tests", "later.sh") ] do
                  let code, _, error =
                      run root [ "start"; "--work-item"; "WI-1"; "--role"; "verification"; "--baseline"; before; "--worktree"; "--evaluator"; "gate-code=" + reference; "--evaluator-command"; "sh tests/later.sh" ]

                  Assert.isTrue (code <> 0) "a start whose evaluator is not in the baseline was accepted"
                  contains "tests/later.sh" error
                  contains (before.Substring(0, 12)) error
                  contains "--baseline" error

              Assert.equal 1 (worktrees root)
              Assert.isTrue (ExecutionStore.list root |> List.isEmpty) "a refused start recorded an execution")
          t "without a worktree the start still declares the files of the checkout" (fun root ->
              let commit = head root
              save root "tests/gate.sh" "exit 0 # newer\n"
              let check = start root ([ "--role"; "verification"; "--baseline"; commit; "--evaluator-command"; "sh tests/gate.sh" ] @ closure)
              Assert.equal (GitWorkspace.fileDigest (Path.Combine(root, "tests", "gate.sh")) |> ok) (evaluator root check).Inputs.Head.Digest
              evaluate 0 root check)
          t "when the evaluator changed since the work began, the refusal says so instead of repeating the same command" (fun root ->
              let work = implementer root
              save root "tests/gate.sh" "exit 0 # newer\n"
              let check = start root ([ "--role"; "verification"; "--worktree"; "--evaluator-command"; "true" ] @ closure)
              evaluate 0 root check
              let error = refused root work
              contains check error
              contains "different version of the evaluator" error
              contains $"praxis execution transition {work} --action abandon" error) ]

    /// A refused start whose worktree existed already leaves nothing of it.
    let private leavesNothing root (setUp: string list) (expected: string list) =
        let branches () = git root [ "for-each-ref"; "--format=%(refname) %(objectname)"; "refs/heads" ]
        let before = branches ()

        let code, _, error =
            run root ([ "start"; "--work-item"; "WI-1"; "--role"; "verification"; "--worktree"; "--evaluator-command"; "true" ] @ setUp)

        Assert.isTrue (code = 2) $"the start exited {code}, not 2: {error}"
        for part in expected do contains part error
        Assert.equal 1 (worktrees root)
        Assert.equal before (branches ())
        Assert.isTrue (ExecutionStore.list root |> List.isEmpty) "a refused start recorded an execution"

    let leftovers =
        [ t "an evaluator a sparse checkout leaves out refuses the start and leaves no worktree or branch" (fun root ->
              git root [ "sparse-checkout"; "set"; "--no-cone"; "/src/" ] |> ignore
              leavesNothing root closure [ "tests/gate.sh"; "sparse" ])
          t "an evaluator that is a symbolic link without its target refuses the start and leaves no worktree or branch" (fun root ->
              File.CreateSymbolicLink(Path.Combine(root, "tests", "link.sh"), "gone.sh") |> ignore
              git root [ "add"; "tests/link.sh" ] |> ignore
              git root [ "commit"; "-q"; "-m"; "link" ] |> ignore
              leavesNothing root [ "--evaluator"; "gate-code=tests/link.sh" ] [ "tests/link.sh"; "symbolic link" ])
          t "a refused start keeps a branch that has a commit of its own" (fun root ->
              // The hook is the only thing that can commit before the start is refused.
              File.CreateSymbolicLink(Path.Combine(root, "tests", "link.sh"), "gone.sh") |> ignore
              git root [ "add"; "tests/link.sh" ] |> ignore
              git root [ "commit"; "-q"; "-m"; "link" ] |> ignore
              let hook = Path.Combine(root, ".git", "hooks", "post-checkout")
              Directory.CreateDirectory(Path.GetDirectoryName hook) |> ignore
              File.WriteAllText(hook, "#!/bin/sh\ngit commit -q --allow-empty -m kept\n")
              File.SetUnixFileMode(hook, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
              let code, _, error = run root [ "start"; "--work-item"; "WI-1"; "--role"; "verification"; "--worktree"; "--evaluator"; "gate-code=tests/link.sh"; "--evaluator-command"; "true" ]
              Assert.equal 2 code
              let kept = git root [ "for-each-ref"; "--format=%(refname:short)"; "refs/heads/praxis" ]
              Assert.isTrue (kept.Trim().Length > 0) "a branch with a commit of its own was deleted"
              contains (kept.Trim()) error) ]

    // ---------------------------------------------- what the refusals advise

    let advice =
        [ t "after a changed evaluator, abandoning and starting again as advised leads to completion" (fun root ->
              let declared = [ "--role"; "implementation"; "--evaluator-command"; "sh tests/gate.sh" ] @ closure
              let first = start root declared
              save root "tests/gate.sh" "exit 0 # newer\n"
              evaluate 3 root first
              contains $"praxis execution transition {first} --action abandon" (refused root first)
              abandon root first
              let second = start root declared
              let error = refused root second
              let next = $"run praxis execution evaluate {second}"
              contains next error
              Assert.isTrue (error.IndexOf next < error.IndexOf "restore") "evaluating comes before restoring or abandoning"
              evaluate 0 root second
              completes root second)
          t "a failed verifier that stays open is named, with the command that abandons it, and then no longer blocks" (fun root ->
              let work = start root ([ "--role"; "implementation"; "--scope"; "feature:a"; "--allow"; "feature:a=src/**" ] @ closure)
              let gate = [ "--role"; "verification"; "--worktree"; "--evaluator-command"; "grep -q good src/a.txt" ] @ closure
              let first = start root gate
              evaluate 3 root first
              let error = refused root work
              contains $"praxis execution transition {first} --action abandon" error
              save root "src/a.txt" "good\n"
              let second = start root gate
              evaluate 0 root second
              let ports = FileExecutionPorts.create root
              let requester: Praxis.Application.Execution.Requester = { Actor = (ExecutionStore.loadEnvelope root work |> ok).Actor }
              let item () = Praxis.Application.Execution.ExecutionBinding.preflightComplete ports requester "WI-1"

              match item () with
              | Error(Praxis.Application.Execution.ExecutionFailure.Refused why) ->
                  contains $"praxis execution transition {first} --action abandon" why
                  contains "verification execution" why
              | other -> failwith $"the open failed verifier did not block: %A{other}"

              abandon root first
              item () |> ok)
          t "a damaged ledger that was never committed has a way out" (fun root ->
              let work, check = implementer root, verifier root
              evaluate 0 root check
              let lines = File.ReadAllLines(ledger root check)
              File.WriteAllLines(ledger root check, Array.append lines [| "{ torn" |])
              let error = refused root work
              contains $"line {lines.Length + 1}" error
              contains "never committed" error
              contains "evaluate" error
              File.WriteAllLines(ledger root check, lines)
              evaluate 0 root check
              completes root work)
          t "a sequence that is not a positive whole number makes the entry unreadable" (fun root ->
              let work, check = implementer root, verifier root
              evaluate 0 root check
              let kept = File.ReadAllText(ledger root check)

              for bad in [ "0"; "-1"; "1.5"; "\"7\""; "null"; "true"; "9223372036854775808" ] do
                  rewrite root check (fun node -> node["sequence"] <- JsonNode.Parse bad)
                  let error = refused root work
                  contains check error
                  contains "cannot be read" error
                  File.WriteAllText(ledger root check, kept)

              completes root work)
          t "an evaluation that cannot be given a next number is refused and records nothing" (fun root ->
              let check = verifier root
              evaluate 0 root check
              rewrite root check (fun node -> node["sequence"] <- JsonValue.Create Int64.MaxValue)
              let kept = File.ReadAllText(ledger root check)
              let code, _, error = run root [ "evaluate"; check ]
              Assert.equal 3 code
              contains "sequence" error
              contains $".ros/executions/{check}/events.jsonl" error
              Assert.equal kept (File.ReadAllText(ledger root check)))
          t "a new verdict is numbered after every readable verdict of a damaged ledger" (fun root ->
              let first, second = verifier root, verifier root
              evaluate 0 root first
              evaluate 0 root first
              File.AppendAllText(ledger root first, "{ torn\n")
              evaluate 0 root second
              Assert.equal 3L ((last root second).["sequence"].GetValue<int64>())) ]

    let cost =
        [ t "one command reads the remote once and each ledger once" (fun root ->
              let ids = [ for _ in 1..4 -> verifier root ]
              let ports = FileExecutionPorts.create root
              Assert.equal (Some "echelon-foundry/example") (ports.Workspace.Repository())
              git root [ "remote"; "set-url"; "origin"; "https://github.com/echelon-foundry/other.git" ] |> ignore
              Assert.equal (Some "echelon-foundry/example") (ports.Workspace.Repository())
              let reads = Collections.Generic.List<string>()
              let counted = { ports with Store = { ports.Store with ReadVerdicts = fun id -> reads.Add id; ports.Store.ReadVerdicts id } }
              let requester: Praxis.Application.Execution.Requester = { Actor = (ExecutionStore.loadEnvelope root ids.Head |> ok).Actor }
              Assert.isTrue (Praxis.Application.Execution.ExecutionBinding.preflightComplete counted requester "WI-1" |> Result.isError) "no verdict yet"
              Assert.equal (List.sort ids) (reads |> Seq.toList |> List.sort)) ]

    let uncommitted =
        [ t "a tracked change under .ros is not uncommitted work, and a one-letter file is" (fun root ->
              save root ".ros/state.json" "{}\n"
              save root "b" "one\n"
              GitFixture.write root ".ros/state.json" "{ }\n"
              Assert.isTrue (not (GitWorkspace.hasUncommittedChanges root)) "Praxis state counted as uncommitted work"
              git root [ "checkout"; "-q"; "--"; ".ros/state.json" ] |> ignore
              GitFixture.write root "b" "two\n"
              Assert.isTrue (GitWorkspace.hasUncommittedChanges root) "a changed file was missed")
          t "quoted names and renames are read as the paths they are" (fun root ->
              let counts expected why = Assert.isTrue (GitWorkspace.hasUncommittedChanges root = expected) why
              let undo () = git root [ "reset"; "-q"; "--hard" ] |> ignore
              save root ".ros/q x" "a long enough state file\nto be recognised as renamed\n"
              GitFixture.write root ".ros/q x" "changed\n"
              counts false "a quoted path under .ros counted"
              undo ()
              git root [ "mv"; ".ros/q x"; ".ros/ü y" ] |> ignore
              counts false "a rename within .ros counted"
              undo ()
              git root [ "mv"; ".ros/q x"; "src/out" ] |> ignore
              counts true "a file renamed out of .ros was missed"
              undo ()
              git root [ "mv"; "src/a.txt"; ".ros/in" ] |> ignore
              counts true "a file renamed into .ros was missed"
              undo ()
              GitFixture.write root "src/a b" "new\n"
              counts true "a new file with a space was missed") ]

    let shell =
        [ t "commands run in the POSIX shell: the system's, or on Windows the one Git for Windows brings" (fun root ->
              Assert.equal [ "/bin/sh" ] (FileExecutionPorts.shells false "/usr/lib/git-core")
              // `git --exec-path` answers with forward slashes on Windows.
              Assert.equal
                  [ "C:/Program Files/Git/bin/sh.exe"; "C:/Program Files/Git/usr/bin/sh.exe" ]
                  (FileExecutionPorts.shells true "C:/Program Files/Git/mingw64/libexec/git-core")
              Assert.equal
                  [ "D:/tools/git/bin/sh.exe"; "D:/tools/git/usr/bin/sh.exe" ]
                  (FileExecutionPorts.shells true "D:\\tools\\git\\clangarm64\\libexec\\git-core\\")
              // Since version 2.56, Git for Windows keeps its programs under ucrt64.
              Assert.equal
                  [ "C:/Program Files/Git/bin/sh.exe"; "C:/Program Files/Git/usr/bin/sh.exe" ]
                  (FileExecutionPorts.shells true "C:/Program Files/Git/ucrt64/libexec/git-core")
              Assert.equal
                  [ "//server/tools/Git/bin/sh.exe"; "//server/tools/Git/usr/bin/sh.exe" ]
                  (FileExecutionPorts.shells true "//server/tools/Git/mingw64/libexec/git-core")
              // Any other layout could name a folder outside the installation, where somebody else may have put a shell.
              for elsewhere in [ "git-core"; "/usr/lib/git-core"; "C:/Git/libexec/git-core"; "tools/Git/mingw64/libexec/git-core"; "C:tools/mingw64/libexec/git-core"; "C:/mingw64/libexec/git-core"; "" ] do
                  Assert.equal [] (FileExecutionPorts.shells true elsewhere)

              for command, code in [ "test ! -e src/a.txt", 1; "test \"$PRAXIS_X\" = 'a b' && git show HEAD:src/a.txt >/dev/null", 0 ] do
                  match FileExecutionPorts.runShell root command [ "PRAXIS_X", "a b" ] with
                  | ObservedFact.CommandExited(_, found) -> Assert.equal code found
                  | other -> failwith $"%A{other}")
          t "an evaluation that cannot run says why" (fun root ->
              let id = verifier root
              File.Delete(Path.Combine(root, "tests", "gate.sh"))
              let code, _, error = run root [ "evaluate"; id ]
              Assert.equal 3 code
              contains "gate.sh does not exist" error) ]

    let tests = shell @ rule @ baseline @ leftovers @ advice @ cost @ uncommitted @ routes
