namespace Praxis.Tests

open System
open System.IO

/// WI-0106, docs/ci-batching.md: commit-driven CI is grouped per ref, never
/// cancels runs on main, debounces before expensive jobs and has timeouts.
/// WI-0129 (GV-CI-BATCH-001 1.1.0, Conditor CIP-001): main is grouped per ref
/// too, never per commit.
[<RequireQualifiedAccess>]
module WorkflowPolicyTests =
    let rec private repositoryRoot (directory: DirectoryInfo) =
        if File.Exists(Path.Combine(directory.FullName, "release.json"))
           && Directory.Exists(Path.Combine(directory.FullName, ".github", "workflows")) then
            directory.FullName
        elif isNull directory.Parent then
            failwith "Could not locate repository root"
        else
            repositoryRoot directory.Parent

    let private read (path: string) =
        let root = repositoryRoot (DirectoryInfo(AppContext.BaseDirectory))
        File.ReadAllText(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))

    let private has (value: string) (text: string) message =
        Assert.isTrue (text.Contains(value, StringComparison.Ordinal)) message

    /// The text of one top-level job: from "  name:" to the next top-level job.
    let private job (workflow: string) (name: string) =
        let lines = workflow.Replace("\r\n", "\n").Split('\n')
        let start = lines |> Array.findIndex (fun line -> line = $"  {name}:")
        let body =
            lines
            |> Array.skip (start + 1)
            |> Array.takeWhile (fun line -> not (line.Length > 2 && line.StartsWith "  " && not (line.StartsWith "   ") && not (line.StartsWith "  #") && line.EndsWith ":"))
        String.Join("\n", body)

    let private jobs (workflow: string) =
        workflow.Replace("\r\n", "\n").Split('\n')
        |> Array.skipWhile (fun line -> line <> "jobs:")
        |> Array.filter (fun line -> line.Length > 3 && line.StartsWith "  " && not (line.StartsWith "   ") && not (line.StartsWith "  #") && line.EndsWith ":")
        |> Array.map (fun line -> line.Trim().TrimEnd(':'))
        |> Array.toList

    /// The workflow-level `concurrency.group` value.
    let concurrencyGroup (workflow: string) =
        workflow.Replace("\r\n", "\n").Split('\n')
        |> Array.skipWhile (fun line -> line <> "concurrency:")
        |> Array.skip 1
        |> Array.takeWhile (fun line -> line.StartsWith "  ")
        |> Array.tryPick (fun line ->
            let trimmed = line.Trim()
            if trimmed.StartsWith "group:" then Some(trimmed.Substring("group:".Length).Trim()) else None)
        |> Option.defaultWith (fun () -> failwith "the workflow has no top-level concurrency group")

    /// The per-ref group every commit-driven workflow uses, main included:
    /// `<prefix>-${{ github.event_name }}-${{ github.ref }}`.
    let perRefGroup (prefix: string) =
        prefix + "-${{ github.event_name }}-${{ github.ref }}"

    let private mainNeverCancelled (workflow: string) (groupPrefix: string) label =
        has "cancel-in-progress: ${{ github.ref != 'refs/heads/main' }}" workflow $"{label}: runs on main must never be cancelled"
        let group = concurrencyGroup workflow
        Assert.equal (perRefGroup groupPrefix) group
        Assert.isTrue (not (group.Contains "github.sha")) $"{label}: a group per commit runs every main push at once (CIP-001, R7-REM-004)"
        Assert.isTrue (not (workflow.Contains "format('main-{0}'")) $"{label}: main must not be keyed by commit"
        Assert.isTrue (not (workflow.Contains "ci-${{ github.sha }}")) $"{label}: a bare SHA group would let a branch at main's SHA cancel main"

    let tests =
        [ { Name = "ci batching: validation groups per ref, never cancels main, and keeps its read-only token"
            Run =
              fun () ->
                  let workflow = read ".github/workflows/praxis-validation.yml"
                  mainNeverCancelled workflow "praxis-validation" "praxis-validation"
                  has "group: praxis-validation-${{ github.event_name }}-" workflow "group must include the event so push and pull_request runs never cancel each other"
                  has "permissions:\n  contents: read\n  attestations: read" workflow "WI-0117's read-only token must be preserved" }

          { Name = "ci batching: every validation job waits for the debounce gate and has a timeout"
            Run =
              fun () ->
                  let workflow = read ".github/workflows/praxis-validation.yml"
                  let debounce = job workflow "debounce"
                  has "if: github.ref != 'refs/heads/main'\n        run: sleep 600" debounce "the quiet period is ten minutes and skips main"
                  has "timeout-minutes: 12" debounce "the debounce job needs a timeout above its sleep"
                  for name in jobs workflow do
                      let body = job workflow name
                      has "timeout-minutes:" body $"{name} needs a timeout"
                      if name <> "debounce" then
                          has "needs: debounce" body $"{name} must wait for the debounce gate" }

          { Name = "ci batching: public site check groups per ref, never cancels main, and has a timeout"
            Run =
              fun () ->
                  let workflow = read ".github/workflows/site.yml"
                  mainNeverCancelled workflow "public-site" "site"
                  has "timeout-minutes:" workflow "site check needs a timeout" }

          { Name = "ci batching: starter validation groups per ref, never cancels main, and has a timeout"
            Run =
              fun () ->
                  let workflow = read "starter/greenfield/.github/workflows/praxis-validation.yml"
                  mainNeverCancelled workflow "${{ github.workflow }}" "starter"
                  has "timeout-minutes:" workflow "starter validation needs a timeout" }

          { Name = "ci batching: command, control and release workflows stay immediate"
            Run =
              fun () ->
                  [ ".github/workflows/praxis-remote.yml"
                    ".github/workflows/praxis-remote-inbox.yml"
                    ".github/workflows/release.yml"
                    ".github/workflows/native-release.yml"
                    ".github/workflows/ros-fs-assets.yml"
                    ".github/workflows/deploy-pages.yml" ]
                  |> List.iter (fun path ->
                      Assert.isTrue (not ((read path).Contains "sleep 600")) $"{path} must not inherit the commit debounce") } ]
