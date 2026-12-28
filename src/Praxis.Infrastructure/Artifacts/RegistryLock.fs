namespace Praxis.Infrastructure.Artifacts

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open Praxis.Application.Artifacts

type RegistryLockSettings =
    { RetryDelay: TimeSpan
      Timeout: TimeSpan
      StaleAfter: TimeSpan }

type RegistryLockLease =
    { Release: unit -> Result<unit, DependencyFailure> }

[<RequireQualifiedAccess>]
module RegistryLock =
    let defaultSettings =
        { RetryDelay = TimeSpan.FromMilliseconds 20.0
          Timeout = TimeSpan.FromSeconds 10.0
          StaleAfter = TimeSpan.FromMinutes 1.0 }

    let private lockFailure operation outcome message =
        { Operation = operation
          Path = None
          Message = message
          Outcome = outcome }

    let lockPath (root: string) (resource: string) =
        let bytes: byte array = Encoding.UTF8.GetBytes resource
        let hash: string = Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()
        Path.Combine(root, ".ros", "locks", $"{hash}.lock")

    /// Text that no other process with the same number shares: numbers are
    /// reused, soonest of all in containers. Linux derives a process's start
    /// time from the current clock, so there the boot and its own tick count
    /// are used, which a clock change cannot alter. `None` when unreadable.
    let private processStart (processId: int) : string option =
        try
            if OperatingSystem.IsLinux() then
                let stat = File.ReadAllText $"/proc/{processId}/stat"
                let boot = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim()
                // Field 22; the name in field 2 may itself contain spaces and parentheses.
                let ticks = stat.Substring(stat.LastIndexOf ')' + 2).Split(' ')[19]
                Some $"{boot}:{ticks}"
            else
                use running = Process.GetProcessById processId
                Some(running.StartTime.ToUniversalTime().ToString "O")
        with _ ->
            None

    /// The owner a lock file records. Lock files written before `processStart`
    /// existed have none.
    let private recordedOwner (text: string) =
        try
            use document = JsonDocument.Parse text
            let root = document.RootElement

            let string (name: string) =
                match root.TryGetProperty name with
                | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
                | _ -> null

            let processId =
                match root.TryGetProperty "pid" with
                | true, value when value.TryGetInt32() |> fst -> value.GetInt32() |> Some
                | _ -> None

            string "ownerToken", processId, Option.ofObj (string "processStart")
        with _ ->
            null, None, None

    let private processIsAlive processId =
        match processId with
        | Some value when value > 0 ->
            try
                use runningProcess = Process.GetProcessById value
                Some true
            with
            | :? ArgumentException -> Some false
            | :? UnauthorizedAccessException -> Some true
            | _ -> None
        | _ -> None

    /// Whether a running process with the owner's number is another one. Only
    /// two known, different start times say so.
    let private numberWasReused processId recordedStart =
        match recordedStart, processId |> Option.bind processStart with
        | Some recorded, Some current -> recorded <> current
        | _ -> false

    /// Readers must not stop the owner from writing or deleting its lock.
    let private readShared (file: string) =
        use stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
        use reader = new StreamReader(stream, Encoding.UTF8)
        reader.ReadToEnd()

    let private removeAbandoned file staleAfter =
        try
            let info = FileInfo file
            let observed = readShared file
            let _, processId, recordedStart = recordedOwner observed

            match processIsAlive processId with
            | Some true when not (numberWasReused processId recordedStart) -> false
            | None when DateTime.UtcNow - info.LastWriteTimeUtc <= staleAfter -> false
            | _ ->
                if readShared file <> observed then
                    false
                else
                    File.Delete file
                    true
        with
        | :? FileNotFoundException -> true
        | :? DirectoryNotFoundException -> true
        // The owner has the file open: it is in use, so wait for it.
        | :? IOException -> false

    let private release file token =
        try
            if not (File.Exists file) then
                Ok()
            else
                let observedToken, _, _ = recordedOwner (readShared file)

                if String.Equals(observedToken, token, StringComparison.Ordinal) then
                    File.Delete file
                    Ok()
                else
                    Error(
                        lockFailure
                            "release artifact registry lock"
                            DependencyOutcome.Indeterminate
                            "registry lock ownership changed before release"
                    )
        with error ->
            Error(
                lockFailure
                    "release artifact registry lock"
                    DependencyOutcome.Indeterminate
                    error.Message
            )

    /// A reclaimed lock gets one immediate retry (including a zero-wait
    /// caller). Repeated disappearance is still contention, not permission
    /// to bypass the deadline or recursively consume the process stack.
    let internal acquireWithOperations resource settings create reclaim : Result<RegistryLockLease, DependencyFailure> =
        let started = Stopwatch.StartNew()
        let mutable immediateReclaimRetry = true
        let mutable result = None
        while result.IsNone do
            try
                result <- Some(Ok(create()))
            with
            | :? IOException ->
                try
                    let removed = reclaim()
                    if removed && immediateReclaimRetry then
                        immediateReclaimRetry <- false
                    elif started.Elapsed >= settings.Timeout then
                        result <- Some(Error(lockFailure "acquire artifact registry lock" DependencyOutcome.Failed
                            $"timed out waiting for Praxis lock '{resource}'"))
                    else Thread.Sleep settings.RetryDelay
                with error ->
                    result <- Some(Error(lockFailure "acquire artifact registry lock" DependencyOutcome.Failed error.Message))
            | error ->
                result <- Some(Error(lockFailure "acquire artifact registry lock" DependencyOutcome.Failed error.Message))
        result.Value

    let acquire root resource settings: Result<RegistryLockLease, DependencyFailure> =
        let file = lockPath root resource
        let directory = Path.GetDirectoryName file
        let token = Guid.NewGuid().ToString "N"
        Directory.CreateDirectory directory |> ignore

        let metadata =
            JsonSerializer.Serialize
                {| pid = Environment.ProcessId
                   processStart = processStart Environment.ProcessId |> Option.toObj
                   ownerToken = token
                   resource = resource
                   acquiredAt = DateTime.UtcNow.ToString("O") |}
            + "\n"

        let create () =
            // `CreateNew` alone makes this exclusive. Refusing readers as well
            // would fail, after creating the file, when one opened it first.
            use stream = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read)
            let bytes = Encoding.UTF8.GetBytes metadata
            stream.Write(bytes, 0, bytes.Length)
            stream.Flush(true)
            { Release = fun () -> release file token }
        acquireWithOperations resource settings create (fun () -> removeAbandoned file settings.StaleAfter)
