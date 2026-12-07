#!/usr/bin/env -S dotnet fsi

open System
open System.Diagnostics
open System.Text.Json
open System.Text.RegularExpressions

let FetchJson endpoint =
    let startInfo =
        ProcessStartInfo(
            "gh",
            UseShellExecute = false,
            RedirectStandardOutput = true
        )

    for arg in
        [
            "api"
            "--hostname"
            "github.com"
            "--method"
            "GET"
            endpoint
        ] do
        startInfo.ArgumentList.Add arg

    use request = Process.Start startInfo
    let json = request.StandardOutput.ReadToEnd()
    request.WaitForExit()

    if request.ExitCode <> 0 then
        failwith "GitHub API request failed."

    json

let ReadText (name: string) (item: JsonElement) =
    match item.TryGetProperty(name) with
    | true, value -> Option.ofObj(value.GetString())
    | false, _ -> None

let RequireText name item =
    ReadText name item
    |> Option.defaultWith(fun () -> failwith $"Missing {name}.")

let FormatPrompt (issueJson: string) (commentJson: string) =
    use issueDocument = JsonDocument.Parse(issueJson)
    use commentDocument = JsonDocument.Parse(commentJson)
    let issue = issueDocument.RootElement
    let comment = commentDocument.RootElement

    if RequireText "issue_url" comment <> RequireText "url" issue then
        failwith "The comment does not belong to the issue."

    let issueUrl = RequireText "html_url" issue
    let issueTitle = RequireText "title" issue

    let issueDescription =
        ReadText "body" issue |> Option.defaultValue String.Empty

    let commentBody = RequireText "body" comment

    let sanitizedComment =
        commentBody.Replace(
            "/pi ",
            "Hey assistant: ",
            StringComparison.OrdinalIgnoreCase
        )

    $"""Issue {issueUrl}: {issueTitle}
Description:
{issueDescription}

Comment/Instructions:
{sanitizedComment}"""

let FetchPrompt (issueNumber: string) (commentId: string) =
    let privateRepo = Environment.GetEnvironmentVariable("PRIVATE_REPO")
    let repoPattern = @"\A[A-Za-z0-9-]+/[A-Za-z0-9_.-]+\z"
    let idPattern = @"\A[1-9][0-9]*\z"

    if
        String.IsNullOrEmpty(privateRepo)
        || not(Regex.IsMatch(privateRepo, repoPattern))
    then
        failwith "Set PRIVATE_REPO to OWNER/REPO."

    if not(Regex.IsMatch(issueNumber, idPattern)) then
        failwith "Invalid issue number."

    if not(Regex.IsMatch(commentId, idPattern)) then
        failwith "Invalid issue comment ID."

    let issueEndpoint = $"repos/{privateRepo}/issues"
    let issueJson = FetchJson $"{issueEndpoint}/{issueNumber}"
    let commentJson = FetchJson $"{issueEndpoint}/comments/{commentId}"
    FormatPrompt issueJson commentJson

let args =
#if INTERACTIVE
    fsi.CommandLineArgs
#else
    Environment.GetCommandLineArgs()
#endif

match args with
| [| _; issueNumber; commentId |] ->
    // JSON encoding preserves trailing newlines in shell command substitution.
    FetchPrompt issueNumber commentId
    |> JsonSerializer.Serialize
    |> Console.WriteLine
| _ -> failwith "Expected two arguments: issue number and comment ID."
