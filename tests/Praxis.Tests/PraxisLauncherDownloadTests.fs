namespace Praxis.Tests

open System
open System.IO
open System.Runtime.InteropServices

/// The pinned `./praxis` launcher and `install-native.sh` retry transient
/// download failures with bounded backoff, fail clearly once the retries are
/// exhausted, and still enforce the release checksum. Runs the real POSIX
/// scripts against a `file://` release, with a fake `curl` first on PATH that
/// fails a chosen number of matching requests (as the GitHub CDN did with
/// `curl: (22) ... error: 618`) and otherwise delegates to the real curl.
/// Skipped on Windows and on platforms without a published native bundle;
/// the PowerShell twins are covered by source assertions.
[<RequireQualifiedAccess>]
module PraxisLauncherDownloadTests =
    let private repositoryFile (relative: string) =
        Path.Combine(CliPort.repositoryRoot.Value, relative)

    let private rid =
        match RuntimeInformation.OSArchitecture with
        | Architecture.X64 when OperatingSystem.IsLinux() -> Some "linux-x64"
        | Architecture.Arm64 when OperatingSystem.IsLinux() -> Some "linux-arm64"
        | Architecture.Arm64 when OperatingSystem.IsMacOS() -> Some "osx-arm64"
        | Architecture.X64 when OperatingSystem.IsMacOS() -> Some "osx-x64"
        | _ -> None

    let private writeExecutable (path: string) (content: string) =
        File.WriteAllText(path, content)
        CliPort.makeExecutable path

    let private realCurl () =
        (CliHarness.run "sh" [ "-c"; "command -v curl" ] []).Out.Trim()

    /// A fake release whose bundle's `praxis` prints `launched`.
    let private release (temporary: string -> string) (rid: string) (corruptChecksum: bool) =
        let root = temporary "praxis-launcher-release"
        let stage = Path.Combine(root, "stage", $"praxis-{rid}")
        Directory.CreateDirectory stage |> ignore
        writeExecutable (Path.Combine(stage, "praxis")) "#!/bin/sh\necho launched \"$@\"\n"
        writeExecutable (Path.Combine(stage, "praxis-bin")) "#!/bin/sh\n"
        writeExecutable (Path.Combine(stage, "echelon")) "#!/bin/sh\n"
        File.WriteAllText(Path.Combine(stage, "VERSION"), "9.9.9\n")
        let asset = $"praxis-{rid}.tar.gz"
        let packed = CliHarness.run "tar" [ "-czf"; Path.Combine(root, asset); "-C"; Path.Combine(root, "stage"); $"praxis-{rid}" ] []
        CliPort.exitCode 0 packed

        let digest =
            if corruptChecksum then
                String('0', 64)
            else
                Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(root, asset)))).ToLowerInvariant()

        File.WriteAllText(Path.Combine(root, "native-checksums.txt"), $"{digest}  {asset}\n")
        root

    /// A `curl` that fails the first `failures` calls whose arguments contain
    /// `pattern`, counting every matching call in `<directory>/calls`.
    let private fakeCurl (temporary: string -> string) (pattern: string) (failures: int) =
        let directory = temporary "praxis-launcher-fake-curl"

        writeExecutable
            (Path.Combine(directory, "curl"))
            $"""#!/bin/sh
case "$*" in
  *{pattern}*)
    n=$(cat "{directory}/calls" 2>/dev/null || echo 0)
    n=$((n + 1))
    echo "$n" > "{directory}/calls"
    if [ "$n" -le {failures} ]; then
      echo "curl: (22) The requested URL returned error: 618" >&2
      exit 22
    fi
    ;;
esac
exec "{realCurl ()}" "$@"
"""

        directory

    let private calls (directory: string) =
        let file = Path.Combine(directory, "calls")
        if File.Exists file then int (File.ReadAllText(file).Trim()) else 0

    /// Runs a copy of the launcher in a project that pins 9.9.9.
    let private launchPinned (pin: string) (temporary: string -> string) (releaseRoot: string) (curlDirectory: string) (attempts: int) =
        let project = temporary "praxis-launcher-project"
        File.WriteAllText(Path.Combine(project, "ros.json"), $"""{{"rosVersion":"{pin}"}}""")
        File.Copy(repositoryFile "starter/greenfield/praxis", Path.Combine(project, "praxis"))
        let home = temporary "praxis-launcher-home"
        let installerUrl = "file://" + repositoryFile "scripts/install-native.sh"
        let path = Environment.GetEnvironmentVariable "PATH" |> Option.ofObj |> Option.defaultValue ""

        let result =
            CliHarness.run
                "sh"
                [ Path.Combine(project, "praxis"); "hello" ]
                [ "ECHELON_HOME", home
                  "PRAXIS_INSTALLER_URL", installerUrl
                  "ECHELON_RELEASE_BASE_URL", $"file://{releaseRoot}"
                  "PRAXIS_DOWNLOAD_ATTEMPTS", string attempts
                  "PRAXIS_DOWNLOAD_RETRY_DELAY", "0"
                  "PATH", curlDirectory + string Path.PathSeparator + path ]

        result, Path.Combine(home, "tools", "praxis", "9.9.9")

    let private launch = launchPinned "9.9.9"

    /// Runs the installer itself with `binaries` first on PATH.
    let private install (home: string) (releaseRoot: string) (binaries: string) (arguments: string list) =
        let path = Environment.GetEnvironmentVariable "PATH" |> Option.ofObj |> Option.defaultValue ""

        CliHarness.run
            "sh"
            ([ repositoryFile "scripts/install-native.sh"; "--install-base"; home ] @ arguments)
            [ "ECHELON_RELEASE_BASE_URL", $"file://{releaseRoot}"
              "PRAXIS_DOWNLOAD_ATTEMPTS", "1"
              "PATH", binaries + string Path.PathSeparator + path ]

    /// A directory whose `name` runs `body`; `real_NAME` in it is the real one.
    let private fakeCommand (name: string) (temporary: string -> string) (body: string) =
        let directory = temporary $"praxis-installer-fake-{name}"
        let real = (CliHarness.run "sh" [ "-c"; $"command -v {name}" ] []).Out.Trim()
        writeExecutable (Path.Combine(directory, name)) $"#!/bin/sh\nreal_{name}='{real}'\n{body}\n"
        directory

    let private fakeCopy = fakeCommand "cp"

    let private names (directory: string) =
        Directory.GetFileSystemEntries directory |> Array.map (fun (entry: string) -> Path.GetFileName entry) |> Array.sort |> Array.toList

    let private bundle = [ "VERSION"; "echelon"; "praxis"; "praxis-bin" ]

    let private supported (body: string -> (string -> string) -> unit) =
        match rid with
        | Some rid when not (OperatingSystem.IsWindows()) -> CliPort.withTemporaries (body rid)
        | _ -> ()

    let tests =
        [ { Name = "praxis launcher: a transient installer download failure is retried and the pinned version installs"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let curl = fakeCurl temporary "install-native.sh" 2
                      let result, installed = launch temporary (release temporary rid false) curl 5
                      CliPort.exitCode 0 result
                      CliPort.matches "launched hello" result.Out
                      CliPort.matches "download attempt 2 of 5 failed" result.Err
                      Assert.equal 3 (calls curl)
                      Assert.isTrue (File.Exists(Path.Combine(installed, "praxis"))) "installed") }

          { Name = "praxis launcher: a transient release asset failure inside the installer is retried"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let curl = fakeCurl temporary ".tar.gz" 3
                      let result, installed = launch temporary (release temporary rid false) curl 5
                      CliPort.exitCode 0 result
                      CliPort.matches "launched hello" result.Out
                      Assert.equal 4 (calls curl)
                      Assert.isTrue (File.Exists(Path.Combine(installed, "praxis"))) "installed") }

          { Name = "praxis launcher: a persistent download failure exits non-zero with a clear message after bounded attempts"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let curl = fakeCurl temporary "install-native.sh" 1000
                      let result, installed = launch temporary (release temporary rid false) curl 3
                      Assert.isTrue (result.Exit <> 0) "must fail"
                      CliPort.matches "could not download .*install-native\\.sh after 3 attempt" result.Err
                      CliPort.matches "Praxis 9\\.9\\.9 was not installed" result.Err
                      Assert.equal 3 (calls curl)
                      Assert.isTrue (not (Directory.Exists installed)) "nothing installed") }

          { Name = "praxis installer: a persistent asset failure fails clearly and installs nothing"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let curl = fakeCurl temporary ".tar.gz" 1000
                      let result, installed = launch temporary (release temporary rid false) curl 3
                      Assert.isTrue (result.Exit <> 0) "must fail"
                      CliPort.matches "Could not download .*\\.tar\\.gz after 3 attempt" result.Err
                      Assert.equal 3 (calls curl)
                      Assert.isTrue (not (Directory.Exists installed)) "nothing installed") }

          { Name = "praxis installer: the checksum is still enforced after a retried download"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let curl = fakeCurl temporary ".tar.gz" 1
                      let result, installed = launch temporary (release temporary rid true) curl 5
                      Assert.isTrue (result.Exit <> 0) "must fail"
                      CliPort.matches "Checksum verification failed" result.Err
                      Assert.equal 2 (calls curl)
                      Assert.isTrue (not (Directory.Exists installed)) "nothing installed") }

          { Name = "praxis launcher and installer: a version that is not MAJOR.MINOR.PATCH is refused before anything is downloaded"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let published = release temporary rid false

                      for version in [ "9.9.9/../../../other-owner"; "9.9.9.9"; "9.9.9-rc.1"; "9.9"; "v9.9.9" ] do
                          let curl = fakeCurl temporary "file:" 0
                          let launched, _ = launchPinned version temporary published curl 1
                          Assert.isTrue (launched.Exit <> 0) $"the launcher must refuse '{version}'"
                          CliPort.contains "no usable pinned version" launched.Err

                          let home = temporary "praxis-installer-home"
                          let installed = install home published curl [ "--version"; version ]
                          Assert.isTrue (installed.Exit <> 0) $"the installer must refuse '{version}'"
                          CliPort.contains "is not an exact MAJOR.MINOR.PATCH version" installed.Err
                          Assert.equal 0 (calls curl)
                          Assert.equal [] (names home)) }

          { Name = "praxis installer: an install interrupted while copying leaves no version directory, and a retry succeeds"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let published = release temporary rid false
                      let home = temporary "praxis-installer-home"
                      let interrupted = fakeCopy temporary "for last; do :; done\nmkdir -p \"$last\"\necho partial > \"$last/praxis\"\nexit 1"
                      let first = install home published interrupted [ "--version"; "9.9.9" ]
                      Assert.isTrue (first.Exit <> 0) "the interrupted install must fail"
                      Assert.equal [] (names (Path.Combine(home, "tools", "praxis")))

                      let retry = install home published (temporary "praxis-installer-no-fakes") [ "--version"; "9.9.9" ]
                      CliPort.exitCode 0 retry
                      Assert.equal bundle (names (Path.Combine(home, "tools", "praxis", "9.9.9")))) }

          { Name = "praxis installer: an install that loses a race succeeds and nests no copy"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let published = release temporary rid false
                      let home = temporary "praxis-installer-home"
                      let target = Path.Combine(home, "tools", "praxis", "9.9.9")
                      // The other install finishes just as this one starts copying.
                      let overtaken = fakeCopy temporary $"[ -d '{target}' ] || \"$real_cp\" -R \"$2\" '{target}'\nexec \"$real_cp\" \"$@\""
                      let result = install home published overtaken [ "--version"; "9.9.9" ]
                      CliPort.exitCode 0 result
                      Assert.equal bundle (names target)
                      Assert.equal [ "9.9.9"; "current" ] (names (Path.Combine(home, "tools", "praxis")))) }

          { Name = "praxis installer: without mv -T, losing a race to two other installs still succeeds"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let published = release temporary rid false
                      let home = temporary "praxis-installer-home"
                      let target = Path.Combine(home, "tools", "praxis", "9.9.9")
                      // One install finishes, and another has just moved into it, as this one moves.
                      let overtaken =
                          fakeCommand
                              "mv"
                              temporary
                              $"[ \"$1\" != -T ] || exit 1\nif [ \"$2\" = '{target}' ]; then cp -R \"$1\" \"$2\"; cp -R \"$1\" \"$2/9.9.9\"; fi\nexec \"$real_mv\" \"$@\""

                      CliPort.exitCode 0 (install home published overtaken [ "--version"; "9.9.9" ])
                      Assert.equal bundle (names target)) }

          { Name = "praxis installer: simultaneous first installs all succeed"
            Run =
              fun () ->
                  supported (fun rid temporary ->
                      let published = release temporary rid false
                      let noFakes = temporary "praxis-installer-no-fakes"

                      for _ in 1..5 do
                          let home = temporary "praxis-installer-home"

                          [| for _ in 1..6 -> Threading.Tasks.Task.Run(fun () -> install home published noFakes [ "--version"; "9.9.9" ]) |]
                          |> Array.iter (fun running -> CliPort.exitCode 0 running.Result)

                          Assert.equal bundle (names (Path.Combine(home, "tools", "praxis", "9.9.9")))
                          Assert.equal [ "9.9.9"; "current" ] (names (Path.Combine(home, "tools", "praxis")))) }

          { Name = "praxis installer: the PowerShell installer checks the version first, and copies beside the target before moving"
            Run =
              fun () ->
                  let installer = File.ReadAllText(repositoryFile "scripts/install-native.ps1")
                  let check = installer.IndexOf @"$Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+\z'"
                  Assert.isTrue (check >= 0 && check < installer.IndexOf "/releases/download/v$Version") "the version check must come before the address"
                  CliPort.contains "[IO.Directory]::Move($staged, $target)" installer
                  Assert.isTrue (not (installer.Contains "Copy-Item -Recurse -Force $sourceRoot $target")) "the installer must not copy straight into the target" }

          { Name = "praxis launcher: the PowerShell launcher and installer retry downloads and keep the checksum comparison"
            Run =
              fun () ->
                  let launcher = File.ReadAllText(repositoryFile "starter/greenfield/praxis.ps1")
                  let installer = File.ReadAllText(repositoryFile "scripts/install-native.ps1")

                  for text in [ launcher; installer ] do
                      CliPort.contains "function Invoke-Download" text
                      CliPort.contains "PRAXIS_DOWNLOAD_ATTEMPTS" text
                      CliPort.contains "Could not download" text

                  Assert.isTrue (not (launcher.Contains "Invoke-WebRequest -UseBasicParsing -Uri $installerUrl")) "launcher uses the retrying download"
                  CliPort.contains "Invoke-Download \"$baseUrl/$asset\" $archive" installer
                  CliPort.contains "if ($expected -ne $actual) { throw \"Checksum verification failed for $asset.\" }" installer } ]
