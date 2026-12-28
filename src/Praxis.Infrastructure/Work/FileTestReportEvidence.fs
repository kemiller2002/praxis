namespace Praxis.Infrastructure.Work

open System
open System.Globalization
open System.IO
open System.Xml
open System.Xml.Linq
open Praxis.Domain.Work

/// Reads a `tests` completion-evidence file as a test report when it is one
/// (a VSTest TRX, or a JUnit XML document). Every other file, including XML
/// that is not a test report or cannot be parsed, is `NotAReport` and keeps
/// its existing meaning: an attestation that the evidence exists.
[<RequireQualifiedAccess>]
module FileTestReportEvidence =
    let private trxNamespace = XNamespace.Get "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
    let private maximumBytes = 16777216L

    let private attribute (name: string) (element: XElement) =
        match element.Attribute(XName.Get name) with
        | null -> None
        | value -> Some value.Value

    let private count (name: string) (element: XElement) =
        match attribute name element with
        | Some text ->
            match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, value -> value
            | _ -> 0
        | None -> 0

    let private failingTrxOutcomes = set [ "failed"; "error"; "timeout"; "aborted" ]

    let private trx (document: XDocument) : TestReportReading =
        let results = document.Root.Descendants(trxNamespace + "UnitTestResult") |> Seq.toList

        let outcome (result: XElement) =
            attribute "outcome" result |> Option.defaultValue "" |> fun value -> value.ToLowerInvariant()

        let summaries = document.Root.Elements(trxNamespace + "ResultSummary") |> Seq.toList

        let failedRun =
            summaries |> List.choose (attribute "outcome") |> List.tryFind (fun value -> failingTrxOutcomes.Contains(value.ToLowerInvariant()))

        let counters =
            summaries
            |> Seq.collect (fun summary -> summary.Elements(trxNamespace + "Counters"))
            |> Seq.tryHead

        let counted names =
            counters |> Option.map (fun element -> names |> List.sumBy (fun name -> count name element)) |> Option.defaultValue 0

        let resultFailures = results |> List.filter (outcome >> failingTrxOutcomes.Contains) |> List.length
        let resultPasses = results |> List.filter (outcome >> (=) "passed") |> List.length

        let finished =
            document.Root.Elements(trxNamespace + "Times")
            |> Seq.tryHead
            |> Option.bind (attribute "finish")
            |> Option.bind (fun text ->
                match DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None) with
                | true, value -> Some value
                | _ -> None)

        let failed = max resultFailures (counted [ "failed"; "error"; "timeout"; "aborted" ])

        match failedRun with
        | Some outcome when failed = 0 -> TestReportReading.FailedRun("TRX", outcome)
        | _ ->
            TestReportReading.Report
                { Format = "TRX"
                  Executed = max results.Length (counted [ "executed" ])
                  // Counters cannot add passes the results do not show.
                  Passed = (if results.IsEmpty then counted [ "passed" ] else resultPasses)
                  Failed = failed
                  FinishedAt = finished }

    let private junit (document: XDocument) : TestReportReading =
        let local (element: XElement) = element.Name.LocalName
        let cases = document.Root.DescendantsAndSelf() |> Seq.filter (fun element -> local element = "testcase") |> Seq.toList

        let has (names: string list) (case: XElement) =
            case.Elements() |> Seq.exists (fun child -> List.contains (local child) names)

        let failing = cases |> List.filter (has [ "failure"; "error" ]) |> List.length
        let skipped = cases |> List.filter (has [ "skipped" ]) |> List.length

        let declared =
            document.Root.DescendantsAndSelf()
            |> Seq.filter (fun element -> local element = "testsuite")
            |> Seq.sumBy (fun suite -> count "failures" suite + count "errors" suite)

        TestReportReading.Report
            { Format = "JUnit"
              Executed = cases.Length - skipped
              Passed = cases.Length - skipped - failing
              Failed = max failing declared
              // JUnit timestamps carry no offset; freshness is not judged.
              FinishedAt = None }

    /// Reads `path` (already resolved inside the repository).
    let read (path: string) : TestReportReading =
        let extension = Path.GetExtension(path).ToLowerInvariant()

        if (extension <> ".trx" && extension <> ".xml") || not (File.Exists path) || FileInfo(path).Length > maximumBytes then
            TestReportReading.NotAReport
        else
            try
                let settings = XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maximumBytes)
                use reader = XmlReader.Create(path, settings)
                let document = XDocument.Load reader

                match document.Root with
                | null -> TestReportReading.NotAReport
                | root when root.Name = trxNamespace + "TestRun" -> trx document
                | root when root.Name.LocalName = "testsuites" || root.Name.LocalName = "testsuite" -> junit document
                | _ -> TestReportReading.NotAReport
            with
            | :? XmlException
            | :? IOException
            | :? UnauthorizedAccessException -> TestReportReading.NotAReport
