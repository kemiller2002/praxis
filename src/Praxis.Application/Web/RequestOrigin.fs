namespace Praxis.Application.Web

open System

/// Which requests the local web servers answer. The servers have no
/// authentication, so a page on another site must not be able to act through
/// the operator's browser: a browser names the page's site in `Origin` or
/// `Sec-Fetch-Site`, and the site it was asked for in `Host`.
[<RequireQualifiedAccess>]
module RequestOrigin =
    [<Literal>]
    let AllowHostOption = "--allow-host"

    /// Takes every `--allow-host NAME` out of the serve options. One without
    /// a name stays behind, for the option parser to reject.
    let rec takeAllowedHosts (arguments: string list) : string list * string list =
        match arguments with
        | AllowHostOption :: name :: rest when not (name.StartsWith "--") ->
            let names, others = takeAllowedHosts rest
            name :: names, others
        | argument :: rest ->
            let names, others = takeAllowedHosts rest
            names, argument :: others
        | [] -> [], []

    let private uri (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, parsed when parsed.Host <> "" -> Some parsed
        | _ -> None

    let private isNamed (names: string list) (host: string) =
        names |> List.exists (fun name -> String.Equals(name, host, StringComparison.OrdinalIgnoreCase))

    let private readOnly = set [ "GET"; "HEAD"; "OPTIONS" ]

    /// Why a request is refused, or `None` when it may be answered. `ownNames`
    /// are the host names this server has anyway, `allowed` those it was given;
    /// `localhost` and any numeric address always count, because another
    /// site's name is what a rebound DNS record needs. Only an `allowed` name
    /// may differ from `Host` in `Origin`: another port on this machine is
    /// another site. A client that is not a browser sends neither `Origin` nor
    /// `Sec-Fetch-Site`, and is not refused for that.
    let refusal (ownNames: string list) (allowed: string list) (methodName: string) (header: string -> string option) : string option =
        let host = header "host" |> Option.map (fun value -> value, uri $"http://{value}")

        let knownHost (value: Uri) =
            value.Host = "localhost" || value.HostNameType <> UriHostNameType.Dns || isNamed (ownNames @ allowed) value.Host

        let sameSite (origin: string) =
            match uri origin, host with
            | Some page, Some(_, Some requested) -> page.Authority = requested.Authority || isNamed allowed page.Host
            | _ -> false

        match host, header "origin", header "sec-fetch-site" with
        | Some(value, parsed), _, _ when not (parsed |> Option.exists knownHost) ->
            Some $"this server does not answer for host '{value}'; start it with {AllowHostOption} NAME to add a name"
        | _ when readOnly.Contains methodName -> None
        | _, Some origin, _ when not (sameSite origin) ->
            Some $"a page on another site ('{origin}') may not change anything here; behind a proxy, start the server with {AllowHostOption} NAME"
        | _, None, Some site when site <> "same-origin" && site <> "none" -> Some "a page on another site may not change anything here"
        | _ -> None
