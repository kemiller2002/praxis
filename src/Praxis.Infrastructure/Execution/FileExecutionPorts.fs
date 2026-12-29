namespace Praxis.Infrastructure.Execution

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Praxis.Application.Execution
open Praxis.Contracts.Execution
open Praxis.Domain.Execution
open Praxis.Domain.Remote

/// The file-system, Git and process implementation of `ExecutionPorts`
/// for one repository root.
[<RequireQualifiedAccess>]
module FileExecutionPorts =
    /// The environment variable a host or launcher sets to the path of its
    /// `praxis.containment-evidence/1` report (PRX-SEC-001/013).
    [<Literal>]
    let ContainmentEvidenceVariable = "PRAXIS_CONTAINMENT_EVIDENCE"

    let private variable (name: string) =
        match Environment.GetEnvironmentVariable name with
        | null
        | "" -> None
        | value -> Some value

    /// Where the POSIX shell may be, best first. Windows has none of its own;
    /// Git for Windows, which Praxis needs anyway, brings one, found from
    /// `git --exec-path` (`<Git>/ucrt64/libexec/git-core`; `mingw64` before 2.56). `bin/sh.exe` also
    /// puts Git and the POSIX tools on the path; a minimal Git has only the other.
    /// Only an installation in a folder of its own on a drive or a network share
    /// counts: elsewhere, somebody else could have put a shell.
    let shells (windows: bool) (gitExecPath: string) =
        if not windows then
            [ "/bin/sh" ]
        else
            let isDrive (part: string) = part.Length = 2 && Char.IsAsciiLetter part[0] && part[1] = ':'

            match gitExecPath.Replace('\\', '/').TrimEnd('/').Split '/' |> Array.toList |> List.rev with
            | "git-core" :: ("libexec" | "lib") :: ("ucrt64" | "mingw64" | "mingw32" | "clang64" | "clangarm64" | "usr") :: install ->
                let own =
                    match List.rev install with
                    | "" :: "" :: _server :: _share :: _ -> true
                    | drive :: _folder :: _ -> isDrive drive
                    | _ -> false

                let install = install |> List.rev |> String.concat "/"
                if own then [ install + "/bin/sh.exe"; install + "/usr/bin/sh.exe" ] else []
            | _ -> []

    let private shell =
        lazy
            (if not (OperatingSystem.IsWindows()) then
                 Ok "/bin/sh"
             else
                 GitWorkspace.execPath Environment.SystemDirectory
                 |> Result.toOption
                 |> Option.map (shells true)
                 |> Option.defaultValue []
                 |> List.tryFind File.Exists
                 |> Option.map Ok
                 |> Option.defaultValue (Error "no POSIX shell was found: Praxis runs commands with the sh of Git for Windows; install Git for Windows and put its git on the PATH"))

    /// Run `command` under the POSIX shell (`sh -c`) in `cwd`, the same on
    /// every system, so a command means the same; the host observes only the
    /// exit code. A process that cannot be started is an unknown outcome,
    /// never a failure or a success.
    let runShell (cwd: string) (command: string) (environment: (string * string) list) =
        match shell.Force() with
        | Error why -> ObservedFact.CommandOutcomeUnknown(command, why)
        | Ok sh ->
            let info = ProcessStartInfo(sh, [ "-c"; command ])
            info.WorkingDirectory <- cwd
            info.UseShellExecute <- false

            for name, value in environment do
                info.Environment[name] <- value

            try
                use p = Process.Start info
                p.WaitForExit()
                ObservedFact.CommandExited(command, p.ExitCode)
            with
            | :? Win32Exception as ex -> ObservedFact.CommandOutcomeUnknown(command, ex.Message)
            | :? InvalidOperationException as ex -> ObservedFact.CommandOutcomeUnknown(command, ex.Message)

    let private parseFile (path: string) : Result<JsonNode, string> =
        if not (File.Exists path) then
            Error $"{path} does not exist"
        else
            try
                match JsonNode.Parse(File.ReadAllText path) with
                | null -> Error $"{path} is empty"
                | node -> Ok node
            with :? JsonException as ex ->
                Error $"{path} is not JSON: {ex.Message}"

    /// `ros.json` `execution`; the empty policy when the file or section is
    /// absent.
    let readPolicy (root: string) : Result<ExecutionPolicy, string> =
        let path = Path.Combine(root, "ros.json")

        if not (File.Exists path) then
            Ok ExecutionPolicy.empty
        else
            parseFile path
            |> Result.bind (fun node ->
                match node with
                | :? JsonObject as o ->
                    let mutable section: JsonNode = null
                    ExecutionJson.readPolicy (if o.TryGetPropertyValue("execution", &section) then Option.ofObj section else None)
                | _ -> Error "ros.json is not an object")

    /// The host-reported containment profile: an explicit file, else the
    /// host's environment variable; nothing reported is `Ok None`.
    let readContainmentEvidence (explicitPath: string option) : Result<ContainmentProfile option, string> =
        match explicitPath |> Option.orElse (variable ContainmentEvidenceVariable) with
        | None -> Ok None
        | Some path -> parseFile path |> Result.bind ExecutionJson.readContainmentEvidence |> Result.map Some

    let remoteExecutor () =
        RemoteIdentity.readExecutor variable
        |> Option.map (fun facts -> facts.Kind + (facts.RunId |> Option.map (fun r -> ":" + r) |> Option.defaultValue ""))

    /// The active telemetry execution a work transition created or kept for
    /// a work item and actor: the envelope it binds shares this ID.
    let activeTelemetryExecution (root: string) (workItemId: string) (actorId: string) =
        Praxis.Infrastructure.Provenance.FileProvenanceRepository.readExecutions root
        |> List.filter (fun view -> view.WorkItemId = workItemId && view.Status = "active" && view.Actor.Id = actorId)
        |> List.sortBy _.StartedAt
        |> List.tryLast
        |> Option.map _.ExecutionId

    /// `write` wraps every envelope/ledger mutation. Unserialized ports are for
    /// callers that already hold the lifecycle lease scope.
    let private build (root: string) (write: (unit -> unit) -> unit) : ExecutionPorts =
        let absolute (relative: string) = Path.GetFullPath(Path.Combine(root, relative))
        // One command, one set of ports: the remote is read at most once.
        let repository = lazy (GitWorkspace.remoteUrl root |> Option.bind Praxis.Domain.Installation.Target.repositoryFromRemote)

        { Store =
            { Load = ExecutionStore.loadEnvelope root
              Save = fun envelope -> write (fun () -> ExecutionStore.saveEnvelope root envelope)
              Exists = ExecutionStore.exists root
              ReadEntries = ExecutionStore.readEntries root
              AppendEntry = fun id entry attribution -> write (fun () -> ExecutionStore.appendEntry root id entry attribution)
              AppendRecord = fun id kind fields -> write (fun () -> ExecutionStore.appendRecord root id kind fields DateTimeOffset.UtcNow)
              AppendVerification = fun id record ->
                  let cell = ref (Ok())
                  write (fun () -> cell.Value <- ExecutionStore.appendVerification root id record)
                  cell.Value
              ReadVerification = ExecutionStore.readVerification root
              ReadVerdicts = ExecutionStore.readVerdicts root
              Attributions = ExecutionStore.attributions root
              ResolvedResources = ExecutionStore.resolvedResources root
              List = fun () -> ExecutionStore.list root
              NewId = fun () -> ExecutionStore.newId DateTimeOffset.UtcNow
              EnvelopePath = ExecutionStore.envelopeFile root }
          Workspace =
            { Root = root
              Head = GitWorkspace.head
              Branch = GitWorkspace.branch
              Resolve = GitWorkspace.resolve
              ChangedPaths = GitWorkspace.changedPaths
              Uncommitted = GitWorkspace.hasUncommittedChanges
              IsAncestor = GitWorkspace.isAncestor
              DirectoryExists = Directory.Exists
              Commits = GitWorkspace.commits
              Digest = GitWorkspace.fileDigest
              Tracked = GitWorkspace.isTracked root
              Holds = GitWorkspace.holdsFile root
              Repository = fun () -> repository.Force()
              CreateWorktree = fun branch path baseline -> GitWorkspace.createWorktree root branch path baseline |> Result.map ignore
              RemoveWorktree = fun path -> GitWorkspace.removeWorktree root path |> Result.map ignore
              DiscardWorktree = GitWorkspace.discardWorktree root
              Absolute = absolute
              Relative = GitWorkspace.relativeTo root }
          Host =
            { Now = fun () -> DateTimeOffset.UtcNow
              Run = runShell
              Policy = fun () -> readPolicy root
              ContainmentEvidence = readContainmentEvidence
              RemoteExecutor = remoteExecutor
              ProviderSession = fun () -> ProviderSession.fromLookup variable } }

    /// Caller holds `ExecutionLifecycleLease.within root` for the whole operation.
    let createLocked (root: string) = build root (fun write -> write ())

    /// Each write separately acquires the lifecycle lease and throws
    /// `ExecutionLifecycleLeaseUnavailable` when it cannot. For operations
    /// that run external commands between writes, so a long-running step,
    /// evaluator or launched worker never holds native locks.
    let createSerialized (root: string) = build root (ExecutionLifecycleLease.required root)

    let create (root: string) = createSerialized root

    /// Lease routing for `execution` CLI verbs (WI-0087). Verbs that run an
    /// external step, evaluator or launcher write under a per-write lease, so
    /// the process never holds native locks; reads need no lease; every other
    /// mutation holds one lifecycle scope.
    let runLeased (root: string) (arguments: string list) (dispatch: ExecutionPorts -> int) : Result<int, string> =
        let perWrite =
            match arguments with
            | "start" :: rest -> List.contains "--launch" rest
            | "step" :: "run" :: _
            | "evaluate" :: _
            | "launch" :: _
            | "show" :: _
            | "actions" :: _
            | "boundary" :: _
            | "containment" :: _
            | "list" :: _ -> true
            | _ -> false
        try
            if perWrite then Ok(dispatch (createSerialized root))
            else ExecutionLifecycleLease.within root (fun () -> dispatch (createLocked root))
        with ExecutionLifecycleLeaseUnavailable reason -> Error reason
