// Validates a generated echelon.release/v2 manifest against the Echelon
// Registry's release-manifest-v2.schema.json (JSON Schema 2020-12), with
// format assertions on.
//
//   dotnet fsi release/validate-release-manifest.fsx -- SCHEMA MANIFEST
//
// Exit 0: valid. Exit 1: invalid (each failing location is printed).
// Exit 2: wrong arguments.
#r "nuget: JsonSchema.Net, 9.5.0"

open System
open System.IO
open System.Text.Json
open Json.Schema

let arguments =
    fsi.CommandLineArgs |> Array.skip 1 |> Array.filter ((<>) "--")

match arguments with
| [| schemaPath; manifestPath |] ->
    let schema = JsonSchema.FromText(File.ReadAllText schemaPath)
    use manifest = JsonDocument.Parse(File.ReadAllBytes manifestPath)
    let options = EvaluationOptions(OutputFormat = OutputFormat.List, RequireFormatValidation = true)
    let result = schema.Evaluate(manifest.RootElement, options)

    if result.IsValid then
        printfn "%s: valid against %s" manifestPath schemaPath
    else
        eprintfn "%s: INVALID against %s" manifestPath schemaPath
        for detail in result.Details do
            if not detail.IsValid && not (isNull detail.Errors) then
                for KeyValue(keyword, message) in detail.Errors do
                    eprintfn "  %O (%s): %s" detail.InstanceLocation keyword message
        exit 1
| _ ->
    eprintfn "usage: dotnet fsi validate-release-manifest.fsx -- SCHEMA MANIFEST"
    exit 2
