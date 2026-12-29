#!/usr/bin/env -S dotnet fsi

open System
// open System.IO -- REMOVED; use AbsDir/AbsFile everywhere
open System.Linq
open System.Net
open System.Net.Http
open System.Text.RegularExpressions

#r "System.Configuration"
open System.Configuration

#r "nuget: Fsdk, Version=0.9.99--date20260618-1029.git-79ec1be"

open Fsdk
open Fsdk.Process
open Fsdk.FSharpUtil

#r "nuget: FSharp.Data, Version=5.0.2"

open FSharp.Data

type AbsFile(fileInfo: System.IO.FileInfo, ?checkExistence: bool) =
    let shouldCheck = defaultArg checkExistence true

    do
        if not(System.IO.Path.IsPathRooted fileInfo.FullName) then
            failwithf
                "AbsFile: path must be absolute, not relative: %s"
                fileInfo.FullName

        if shouldCheck && not fileInfo.Exists then
            raise <| System.IO.FileNotFoundException fileInfo.FullName

    member self.PathlessNameWithoutExtension =
        System.IO.Path.GetFileNameWithoutExtension fileInfo.Name

    member self.PathlessNameWithExtension = fileInfo.Name

    member self.FullPath =
        let path = fileInfo.FullName

        if path.Contains(" ") then
            "\"" + path + "\""
        else
            path

    member self.Exists = fileInfo.Exists

    member self.WriteAllText(contents: string) =
        System.IO.File.WriteAllText(fileInfo.FullName, contents)

    new(path: string, ?checkExistence: bool) =
        if not(System.IO.Path.IsPathRooted path) then
            failwithf "AbsFile secondary ctor received a relative path: %s" path

        AbsFile(System.IO.FileInfo(path), ?checkExistence = checkExistence)

type AbsDir(dirInfo: System.IO.DirectoryInfo, ?checkExistence: bool) =
    let shouldCheck = defaultArg checkExistence true

    do
        if not(System.IO.Path.IsPathRooted dirInfo.FullName) then
            failwithf
                "AbsDir: path must be absolute, not relative: %s"
                dirInfo.FullName

        if shouldCheck && not dirInfo.Exists then
            raise <| System.IO.DirectoryNotFoundException dirInfo.FullName

    member self.PathlessName = dirInfo.Name

    member self.UnquotedFullPath = dirInfo.FullName

    member self.FullPath =
        let path = self.UnquotedFullPath

        if path |> Seq.exists Char.IsWhiteSpace then
            "\"" + path + "\""
        else
            path

    member self.Exists = dirInfo.Exists

    member self.Create() =
        dirInfo.Create()

    member self.Delete(recursive: bool) =
        dirInfo.Delete(recursive)

    member self.CombineDir(subPath: string, ?checkExistence: bool) =
        System.IO.Path.Combine(dirInfo.FullName, subPath)
        |> System.IO.DirectoryInfo
        |> fun dirInfo -> AbsDir(dirInfo, ?checkExistence = checkExistence)

    member self.CombineFile(subPath: string, ?checkExistence: bool) =
        System.IO.Path.Combine(dirInfo.FullName, subPath)
        |> System.IO.FileInfo
        |> fun fileInfo -> AbsFile(fileInfo, ?checkExistence = checkExistence)

    new(path: string, ?checkExistence: bool) =
        if not(System.IO.Path.IsPathRooted path) then
            failwithf "AbsDir secondary ctor received a relative path: %s" path

        AbsDir(System.IO.DirectoryInfo(path), ?checkExistence = checkExistence)

let initialDir = System.IO.Directory.GetCurrentDirectory() |> AbsDir

let gitPointerFileName = ".git"
let bareRepoDirName = ".bare"

let errUsage =
    (1,
     $"Usage: dotnet fsi {__SOURCE_FILE__} <repoUrl|folderPath|prUrl> [branchName]")

let ErrDirectoryDoesNotExist path =
    (2, sprintf "Directory '%s' does not exist." path)

let ErrDirectoryIsNotClone path =
    (3, sprintf "Directory '%s' already exists but is not a clone." path)

let errCannotDetermineRemoteName =
    (4,
     "Both 'upstream' and 'origin' remotes already exist and the new remote is not a fork. Cannot determine a name for the new remote.")

let errGitHubApiConnectionFailedCannotCheckIfGitHubRepoIsForkOrNot =
    (5,
     "Could not check whether the repo is a GitHub fork: check your internet connection?")

let errPrAlreadyEncodesBranchName =
    (6,
     "A PR URL already encodes the branch name. Do not specify a second argument.")

let errGitFetchAllFailed =
    (7, "Git fetch --all failed: check your internet connection?")

let errGitCloneFailed = (8, "Git clone failed: check your internet connection?")

let ErrNotGitHubCannotDetermineRemoteName dir =
    (9,
     sprintf
         "Directory '%s' already exists; URL is not GitHub so API cannot be queried to find best name for new remote"
         dir)

let errInvalidPrUrl =
    (10,
     "Invalid PR URL. Expected format: https://github.com/<owner>/<repo>/pull/<number>")

let errFailedToFetchPrData =
    (11,
     "Failed to fetch PR data from GitHub API: check your internet connection?")

let errPrNotFoundOrUnauthorized =
    (12,
     "Failed to fetch PR data from GitHub API: unauthorized or PR not found (is the repository private?)")

type ArgType =
    | Url of fullUrl: string * owner: string
    | FolderName

type InitialState =
    {
        RepoAndFolderName: string
        ArgType: ArgType
        AlreadyCloned: bool
    }

type RemoteHeads =
    {
        DefaultBranch: Option<string>
        Branches: Collections.Generic.IReadOnlySet<string>
    }

type Worktree =
    {
        Dir: AbsDir
        Branch: string
        Head: string
        // A local branch can track a different name, e.g. live tracks
        // (Some "origin", "release"). Without an upstream, (None, "topic")
        // means to look for the local name "topic" on every remote.
        TrackingBranch: Option<string> * string
        Locked: bool
    }

type WorktreeSource =
    | ExistingBranch of remote: string
    | NewBranch of startPoint: Option<string * string>

let IsUrl(str: string) : bool =
    str.Contains("://")
    || str.StartsWith("git@", StringComparison.OrdinalIgnoreCase)

let prUrlRegex =
    Regex(
        @"^https?://github\.com/(?<owner>[^/]+)/(?<repo>[^/]+)/pull/(?<number>\d+)/?$",
        RegexOptions.IgnoreCase
    )

let TryParseGitHubPullRequestUrl
    (str: string)
    : Option<string * string * string> =
    if not(str.Contains("github.com", StringComparison.OrdinalIgnoreCase)) then
        None
    else
        let matchInfo = prUrlRegex.Match str

        if matchInfo.Success then
            Some(
                matchInfo.Groups.["owner"].Value,
                matchInfo.Groups.["repo"].Value,
                matchInfo.Groups.["number"].Value
            )
        else
            None

let IsGitHubPullRequestUrl(str: string) : bool =
    TryParseGitHubPullRequestUrl str |> Option.isSome

let ExtractGhOwnerAndRepoNameFromUrl(maybeUrl: string) =
    if not(IsUrl maybeUrl) then
        failwith <| "Can't extract URL details from non-URL: " + maybeUrl

    let url = maybeUrl

    let pathPart =
        if url.StartsWith("git@", StringComparison.OrdinalIgnoreCase) then
            let colonIndex = url.IndexOf ':'
            url.Substring(colonIndex + 1)
        else
            (Uri url).AbsolutePath.TrimStart '/'

    let owner = pathPart.TrimEnd('/').Split('/').[0]

    let repoName =
        let pathPart =
            if url.StartsWith("git@", StringComparison.OrdinalIgnoreCase) then
                // SCP-style SSH URL: git@host:path/to/repo.git
                let colonIndex = url.IndexOf(':')

                if colonIndex < 0 then
                    failwith "Invalid SCP-style git URL: missing ':' separator"

                url.Substring(colonIndex + 1)
            else
                // Standard URI (https, ssh://, file://, etc.)
                let uri = Uri url
                uri.AbsolutePath

        let segments = pathPart.TrimEnd('/').Split('/')
        let lastSegmentOpt = Array.tryLast segments

        match lastSegmentOpt with
        | None -> failwith "Unreachable"
        | Some lastSegment ->
            if lastSegment.EndsWith(".git", StringComparison.OrdinalIgnoreCase) then
                lastSegment.Substring(0, lastSegment.Length - ".git".Length)
            else
                lastSegment

    (owner, repoName)

let CreateGitHubHttpClient() =
    let httpClient = new HttpClient()
    httpClient.DefaultRequestHeaders.UserAgent.ParseAdd "newTree.fsx"
    httpClient

let CheckIsGitHubFork (owner: string) (repo: string) : Option<bool> =
    use httpClient = CreateGitHubHttpClient()
    let apiUrl = sprintf "https://api.github.com/repos/%s/%s" owner repo

    try
        let response =
            httpClient.GetStringAsync apiUrl
            |> Async.AwaitTask
            |> Async.RunSynchronously

        Some(response.Contains "\"fork\":true")
    with
    | _ -> None

let IsUnauthorizedOrNotFound(ex: Exception) : bool =
    match FindException<HttpRequestException> ex with
    | Some httpRequestException ->
        match Option.ofNullable httpRequestException.StatusCode with
        | Some statusCode when
            statusCode = HttpStatusCode.NotFound
            || statusCode = HttpStatusCode.Unauthorized
            || statusCode = HttpStatusCode.Forbidden
            ->
            true
        | _ -> false
    | None -> false

let ResolvePrUrl(prUrl: string) : string * string =
    let owner, repo, prNumber =
        match TryParseGitHubPullRequestUrl prUrl with
        | Some(owner, repo, number) -> owner, repo, number
        | None ->
            let exitCode, errMsg = errInvalidPrUrl
            Console.Error.WriteLine errMsg
            Environment.Exit exitCode
            failwith <| "Unreachable because of: " + errMsg

    let apiUrl = $"https://api.github.com/repos/{owner}/{repo}/pulls/{prNumber}"

    use httpClient = CreateGitHubHttpClient()

    let response =
        try
            httpClient.GetStringAsync(apiUrl).Result
        with
        | ex ->
            let exitCode, errMsg =
                if IsUnauthorizedOrNotFound ex then
                    errPrNotFoundOrUnauthorized
                else
                    errFailedToFetchPrData

            Console.Error.WriteLine errMsg
            Environment.Exit exitCode
            failwith <| "Unreachable because of: " + errMsg

    let prJson = JsonValue.Parse response

    let headRepoUrl =
        prJson
            .GetProperty("head")
            .GetProperty("repo")
            .GetProperty("ssh_url")
            .AsString()

    let headBranch =
        prJson
            .GetProperty("head")
            .GetProperty("ref")
            .AsString()

    Console.WriteLine $"PR #{prNumber} source repo: {headRepoUrl}"
    Console.WriteLine $"PR #{prNumber} source branch: {headBranch}"
    headRepoUrl, headBranch


let AllRemotes(cloneDir: AbsDir) =
    if not cloneDir.Exists then
        failwithf
            "BUG: can't check remotes if repo directory doesn't exist: %s"
            cloneDir.FullPath

    let remoteOutput =
        Process
            .ExecDefault(
                sprintf "git -C %s remote --verbose" cloneDir.FullPath,
                echo = Echo.Off
            )
            .UnwrapDefault()

    Misc.CrossPlatformStringSplitInLines remoteOutput
    |> Seq.map(fun line -> line.Trim())
    |> Seq.filter(fun trimmed -> not(String.IsNullOrEmpty trimmed))
    |> Seq.choose(fun trimmed ->
        let parts =
            trimmed.Split(
                [| ' '; '\t' |],
                StringSplitOptions.RemoveEmptyEntries
            )

        if parts.Length >= 2 then
            Some(parts.[0], parts.[1])
        else
            None
    )
    |> Seq.distinctBy fst
    |> Map.ofSeq

let TryFindRemote (remotes: Map<string, string>) (fullUrl: string) =
    remotes
    |> Map.tryPick(fun name url ->
        if url.Contains fullUrl then
            Some name
        else
            None
    )

let GetCurrentHeadBranch(cloneDir: AbsDir) =
    Process
        .ExecDefault(
            sprintf "git -C %s symbolic-ref --short HEAD" cloneDir.FullPath,
            echo = Echo.Off
        )
        .UnwrapDefault(throwWhenWarnings = false)
        .Trim()

// Read the configuration directly: Git cannot resolve @{upstream} if a
// previous run already dropped the corresponding fetch refspec.
let GetBranchTrackingConfig(cloneDir: AbsDir) =
    let result =
        Process.ExecDefault(
            sprintf
                "git -C %s config --get-regexp ^branch[.].*[.](remote|merge)$"
                cloneDir.FullPath,
            echo = Echo.Off
        )

    match result.Result with
    | ProcessResultState.Error(1, _) -> Map.empty // No matching settings.
    | _ ->
        result.UnwrapDefault()
        |> Misc.CrossPlatformStringSplitInLines
        |> Seq.choose(fun line ->
            match line.Split(' ', 2) with
            | [| key; value |] -> Some(key, value)
            | _ -> None
        )
        |> Map.ofSeq

let TryStripPrefix (prefix: string) (value: string) =
    if value.StartsWith(prefix, StringComparison.Ordinal) then
        Some(value.Substring prefix.Length)
    else
        None

let GetRemoteHeads (cloneDir: AbsDir) remote =
    // --heads excludes HEAD. Ask for both in the same round trip.
    let output =
        Process
            .ExecDefault(
                sprintf
                    "git -C %s ls-remote --symref %s HEAD refs/heads/*"
                    cloneDir.FullPath
                    remote,
                echo = Echo.Off
            )
            .UnwrapDefault()

    let refs =
        Misc.CrossPlatformStringSplitInLines output
        |> Seq.choose(fun line ->
            match line.Split('\t') with
            | [| value; name |] -> Some(value, name)
            | _ -> None
        )

    let defaultBranch =
        refs
        |> Seq.tryPick(
            function
            | value, "HEAD" -> TryStripPrefix "ref: refs/heads/" value
            | _ -> None
        )

    let branches = refs |> Seq.choose(snd >> TryStripPrefix "refs/heads/")

    {
        DefaultBranch = defaultBranch
        Branches = branches.ToHashSet(StringComparer.Ordinal)
    }

let GetExistingWorktrees(cloneDir: AbsDir) =
    let config = GetBranchTrackingConfig cloneDir
    let headsPrefix = "refs/heads/"

    let trackingBranch localBranch =
        let remote = Map.tryFind $"branch.{localBranch}.remote" config

        let merge =
            Map.tryFind $"branch.{localBranch}.merge" config
            |> Option.bind(TryStripPrefix headsPrefix)

        match remote, merge with
        | Some name, Some branch -> Some name, branch
        // Worktrees created without an upstream still use the local name.
        | _ -> None, localBranch

    let output =
        Process
            .ExecDefault(
                sprintf
                    "git -C %s worktree list --porcelain -z"
                    cloneDir.FullPath,
                echo = Echo.Off
            )
            .UnwrapDefault()

    // Git separates fields with one NUL and worktrees with two.
    let fieldSeparator = '\000'
    let entrySeparator = String(fieldSeparator, 2)

    output.Split(entrySeparator, StringSplitOptions.RemoveEmptyEntries)
    |> Seq.choose(fun entry ->
        let fields = entry.Split fieldSeparator

        let field prefix =
            fields |> Array.tryPick(TryStripPrefix prefix)

        match field "worktree ", field "HEAD ", field("branch " + headsPrefix)
            with
        | Some path, Some head, Some branch ->
            Some
                {
                    // Git also lists worktrees whose directories are gone.
                    Dir = AbsDir(path, checkExistence = false)
                    Branch = branch
                    Head = head
                    TrackingBranch = trackingBranch branch
                    Locked =
                        fields
                        |> Array.exists(fun field -> field.StartsWith "locked")
                }
        | _ -> None // Bare repository or detached HEAD.
    )
    |> Seq.toList

let ValidateDirIsClone(cloneDir: AbsDir) =
    let gitFile =
        cloneDir.CombineFile(gitPointerFileName, checkExistence = false)

    let bareDir = cloneDir.CombineDir(bareRepoDirName, checkExistence = false)

    if not gitFile.Exists || not bareDir.Exists then
        let exitCode, errMsg = ErrDirectoryIsNotClone cloneDir.PathlessName
        Console.Error.WriteLine errMsg
        Environment.Exit exitCode

let rawArgs = Misc.FsxOnlyArguments()

if rawArgs.Length < 1 || rawArgs.Length > 2 then
    let exitCode, errMsg = errUsage
    Console.Error.WriteLine errMsg
    Environment.Exit exitCode

let isPrUrl = IsGitHubPullRequestUrl rawArgs.[0]

// If single arg is a PR URL, resolve it to repo URL + branch before proceeding
let resolvedArgs =
    if isPrUrl then
        if rawArgs.Length = 2 then
            let exitCode, errMsg = errPrAlreadyEncodesBranchName
            Console.Error.WriteLine errMsg
            Environment.Exit exitCode

        let headRepoUrl, headBranch = ResolvePrUrl rawArgs.[0]
        [ headRepoUrl; headBranch ]
    else
        rawArgs

let initialState =
    let firstArg = resolvedArgs.[0]

    if IsUrl firstArg then
        let owner, repoAndFolderName = ExtractGhOwnerAndRepoNameFromUrl firstArg

        let cloneDir =
            initialDir.CombineDir(repoAndFolderName, checkExistence = false)

        let existing = cloneDir.Exists

        if existing then
            ValidateDirIsClone cloneDir
        else
            cloneDir.Create()

        {
            RepoAndFolderName = repoAndFolderName
            ArgType = Url(firstArg, owner)
            AlreadyCloned = existing
        }
    else
        let cloneDir = initialDir.CombineDir(firstArg, checkExistence = false)

        if not cloneDir.Exists then
            let exitCode, errMsg = ErrDirectoryDoesNotExist cloneDir.FullPath
            Console.Error.WriteLine errMsg
            Environment.Exit exitCode

        ValidateDirIsClone cloneDir

        {
            RepoAndFolderName = firstArg
            ArgType = FolderName
            AlreadyCloned = true
        }

let cloneDir = initialDir.CombineDir(initialState.RepoAndFolderName)

match initialState with
| {
      ArgType = Url(fullUrl, owner)
      AlreadyCloned = false
      RepoAndFolderName = repoAndFolderName
  } ->
    try
        Process
            .ExecDefault(
                sprintf
                    "git -C %s clone --single-branch --bare %s %s"
                    cloneDir.FullPath
                    fullUrl
                    bareRepoDirName
            )
            .UnwrapDefault(throwWhenWarnings = false)
        |> ignore<string>
    with
    | _ ->
        // Clean up the directory we created
        cloneDir.Delete(true)
        let exitCode, errMsg = errGitCloneFailed
        Console.Error.WriteLine errMsg
        Environment.Exit exitCode

    // Create .git file pointing to ./.bare (using F# instead of echo)
    let gitFile =
        cloneDir.CombineFile(gitPointerFileName, checkExistence = false)

    gitFile.WriteAllText(
        sprintf "gitdir: ./%s" bareRepoDirName + Environment.NewLine
    )

    let isGitHubUrl =
        fullUrl.Contains("github.com", StringComparison.OrdinalIgnoreCase)

    // If repo is a GitHub fork, rename 'origin' remote to '<owner>Fork'
    if isGitHubUrl then
        match CheckIsGitHubFork owner repoAndFolderName with
        | None ->
            Console.Error.WriteLine(
                "Could not check whether the repo is a GitHub fork. Skipping remote rename."
            )
        | Some isFork ->
            if isFork then
                let newRemoteName = sprintf "%sFork" owner

                Process
                    .ExecDefault(
                        sprintf
                            "git -C %s remote rename origin %s"
                            cloneDir.FullPath
                            newRemoteName
                    )
                    .UnwrapDefault(throwWhenWarnings = false)
                |> ignore<string>

| {
      ArgType = Url(fullUrl, owner)
      AlreadyCloned = true
      RepoAndFolderName = repoAndFolderName
  } ->
    let remoteMap = AllRemotes cloneDir

    match TryFindRemote remoteMap fullUrl with
    | Some _ -> ()
    | None ->
        let newRemoteName =
            let isGitHubUrl =
                fullUrl.Contains(
                    "github.com",
                    StringComparison.OrdinalIgnoreCase
                )

            if not isGitHubUrl then
                let exitCode, errMsg =
                    ErrNotGitHubCannotDetermineRemoteName repoAndFolderName

                Console.Error.WriteLine errMsg
                Environment.Exit exitCode
                failwith <| "Unreachable because of: " + errMsg

            match CheckIsGitHubFork owner repoAndFolderName with
            | Some false ->
                if not(Map.containsKey "upstream" remoteMap) then
                    "upstream"
                elif not(Map.containsKey "origin" remoteMap) then
                    "origin"
                else
                    let exitCode, errMsg = errCannotDetermineRemoteName

                    Console.Error.WriteLine errMsg

                    Environment.Exit exitCode
                    failwith <| "Unreachable because of: " + errMsg
            | Some true -> sprintf "%sFork" owner
            | None ->
                let exitCode, errMsg =
                    errGitHubApiConnectionFailedCannotCheckIfGitHubRepoIsForkOrNot

                Console.Error.WriteLine errMsg

                Environment.Exit exitCode
                failwith <| "Unreachable because of: " + errMsg

        Process
            .ExecDefault(
                sprintf
                    "git -C %s remote add %s %s"
                    cloneDir.FullPath
                    newRemoteName
                    fullUrl
            )
            .UnwrapDefault(throwWhenWarnings = false)
        |> ignore<string>
| _ -> ()

let remotes = AllRemotes cloneDir

let inputUrlRemote =
    match initialState.ArgType with
    | Url(fullUrl, _) -> TryFindRemote remotes fullUrl
    | FolderName -> None

// A PR already identifies the source. Filter before ls-remote so unrelated
// forks are neither contacted nor reconfigured by ConfigureFetch.
let remotesToQuery =
    if isPrUrl then
        let primaryRemote =
            if Map.containsKey "upstream" remotes then
                "upstream"
            else
                "origin"

        remotes
        |> Map.filter(fun name _ ->
            Some name = inputUrlRemote || name = primaryRemote
        )
    else
        remotes

let remoteHeads =
    remotesToQuery |> Map.map(fun name _ -> GetRemoteHeads cloneDir name)

let headBranch =
    inputUrlRemote
    |> Option.bind(fun name -> remoteHeads.[name].DefaultBranch)
    |> Option.defaultWith(fun () -> GetCurrentHeadBranch cloneDir)

let branchName =
    resolvedArgs |> List.tryItem 1 |> Option.defaultValue headBranch

let branchFolderName = branchName.Replace('/', '-').Replace('\\', '-')

let worktreeSource =
    let priority(name, _) =
        match name with
        | _ when Some name = inputUrlRemote -> 0
        | "upstream" -> 1
        | "origin" -> 2
        | _ when name.EndsWith("Fork", StringComparison.OrdinalIgnoreCase) -> 4
        | _ -> 3

    let preferredRemotes = remoteHeads |> Map.toList |> List.sortBy priority

    let tryFindBranch selectBranch =
        preferredRemotes
        |> List.tryPick(fun (remote, heads) ->
            let branch = selectBranch heads

            if heads.Branches.Contains branch then
                Some(remote, branch)
            else
                None
        )

    // An exact match on any remote takes precedence over creating a branch.
    match tryFindBranch(fun _ -> branchName) with
    | Some(remote, _) -> ExistingBranch remote
    | None ->
        tryFindBranch(fun heads -> defaultArg heads.DefaultBranch headBranch)
        |> NewBranch

let mainBranches = [ "main"; "master"; "trunk"; "stable" ]

// A fork's main branch may contain changes not merged upstream. The
// requested URL affects where we check out a branch, not what counts as merged.
let mergeTargets =
    let targets remote =
        match Map.tryFind remote remoteHeads with
        | None -> List.Empty
        | Some heads ->
            mainBranches
            |> List.filter heads.Branches.Contains
            |> List.map(fun branch -> remote, branch)

    match targets "upstream" with
    | [] -> targets "origin"
    | upstream -> upstream

let existingWorktrees = GetExistingWorktrees cloneDir

let branchesToTrack =
    [
        for tree in existingWorktrees do
            tree.TrackingBranch
        for remote, branch in mergeTargets do
            Some remote, branch
        if isPrUrl then
            // The fork and the primary remote can have different defaults.
            for KeyValue(remote, heads) in remoteHeads do
                Some remote, defaultArg heads.DefaultBranch headBranch
        else
            None, headBranch
        match worktreeSource with
        | ExistingBranch _ -> None, branchName
        | NewBranch(Some(remote, branch)) -> Some remote, branch
        | NewBranch None -> ()
    ]

let TryGetFetchBranch remoteName (heads: RemoteHeads) (remote, branch) =
    match remote with
    | Some name when name <> remoteName -> None
    | _ when heads.Branches.Contains branch -> Some branch
    | _ -> None

let ConfigureFetch(remoteName, heads) =
    let existingBranches =
        branchesToTrack
        |> List.choose(TryGetFetchBranch remoteName heads)
        |> List.distinct

    let hasFetchRefspec =
        match
            Process
                .ExecDefault(
                    sprintf
                        "git -C %s config --get-all remote.%s.fetch"
                        cloneDir.FullPath
                        remoteName,
                    echo = Echo.Off
                )
                .Result
            with
        | ProcessResultState.Error _ -> false
        | _ -> true

    // Git can only prune refs covered by the current fetch refspecs.
    // A stale fork/fix would block the creation of fork/fix/sub.
    if hasFetchRefspec then
        Process
            .ExecDefault(
                sprintf "git -C %s remote prune %s" cloneDir.FullPath remoteName
            )
            .UnwrapDefault(throwWhenWarnings = false)
        |> ignore<string>

    let maybeSetBranchesCmd =
        match existingBranches, hasFetchRefspec with
        | [], false -> None
        | [], true ->
            Some(
                sprintf
                    "git -C %s remote set-branches %s"
                    cloneDir.FullPath
                    remoteName
            )
        | branches, false ->
            Some(
                sprintf
                    "git -C %s remote set-branches --add %s %s"
                    cloneDir.FullPath
                    remoteName
                    (String.Join(" ", branches))
            )
        | branches, true ->
            Some(
                sprintf
                    "git -C %s remote set-branches %s %s"
                    cloneDir.FullPath
                    remoteName
                    (String.Join(" ", branches))
            )

    match maybeSetBranchesCmd with
    | None -> ()
    | Some setBranchesCmd ->
        Process
            .ExecDefault(setBranchesCmd)
            .UnwrapDefault(throwWhenWarnings = false)
        |> ignore<string>

    // Without a refspec Git falls back to fetching HEAD, which need not exist.
    if List.isEmpty existingBranches then
        None
    else
        Some remoteName

match remoteHeads |> Map.toList |> List.choose ConfigureFetch with
| [] -> ()
| remotesToFetch ->
    Process
        .ExecDefault(
            sprintf
                "git -C %s fetch --multiple --jobs=0 --prune %s"
                cloneDir.FullPath
                (String.concat " " remotesToFetch)
        )
        .UnwrapDefault(throwWhenWarnings = false)
    |> ignore<string>

let GetMergedRefs() =
    // Repeated --merged filters select commits reachable from any tip.
    let filters =
        mergeTargets
        |> List.map(fun (remote, branch) ->
            $"--merged=refs/remotes/{remote}/{branch}"
        )
        |> String.concat " "

    let output =
        Process
            .ExecDefault(
                sprintf
                    "git -C %s for-each-ref %s --format=%%(refname) refs/heads refs/remotes"
                    cloneDir.FullPath
                    filters,
                echo = Echo.Off
            )
            .UnwrapDefault()

    Misc.CrossPlatformStringSplitInLines output |> Set.ofSeq

let TryRemoveWorktree(tree: Worktree) =
    // The checkout may have changed during the fetch. Verify the branch
    // and check for local files, even those hidden by the user's settings.
    let isClean output =
        let lines = Misc.CrossPlatformStringSplitInLines output

        Seq.contains $"# branch.head {tree.Branch}" lines
        && Seq.contains $"# branch.oid {tree.Head}" lines
        && Seq.forall (fun (line: string) -> line.StartsWith "# ") lines

    let status =
        Process.ExecDefault(
            $"git -C {tree.Dir.FullPath} status --porcelain=v2 --branch --no-ahead-behind --ignored --untracked-files=normal",
            echo = Echo.Off
        )

    match status.Result with
    | ProcessResultState.Success output when isClean output ->
        let removal =
            Process.ExecDefault(
                $"git -C {cloneDir.FullPath} worktree remove {tree.Dir.FullPath}"
            )

        match removal.Result with
        | ProcessResultState.Error _ ->
            Console.Error.WriteLine
                $"Could not remove worktree '{tree.Dir.UnquotedFullPath}'."
        | _ -> ()
    | _ ->
        Console.WriteLine
            $"Keeping worktree '{tree.Dir.UnquotedFullPath}': could not confirm a clean checkout of '{tree.Branch}'."

if not mergeTargets.IsEmpty && not existingWorktrees.IsEmpty then
    let mergedRefs = GetMergedRefs()

    let isMerged tree =
        // A stale local checkout can be merged even though its tracked
        // branch has new work. Only check remote refs that still exist.
        let trackingBranchMerged remote heads =
            match TryGetFetchBranch remote heads tree.TrackingBranch with
            | Some branch ->
                mergedRefs.Contains $"refs/remotes/{remote}/{branch}"
            | None -> true

        mergedRefs.Contains $"refs/heads/{tree.Branch}"
        && Map.forall trackingBranchMerged remoteHeads

    let separator = string System.IO.Path.DirectorySeparatorChar
    let currentDir = initialDir.UnquotedFullPath + separator

    for tree in existingWorktrees do
        let path = tree.Dir.UnquotedFullPath + separator

        if not tree.Locked
           && tree.Dir.Exists
           && not(mainBranches |> List.contains tree.Branch)
           && not(
               currentDir.StartsWith(path, StringComparison.OrdinalIgnoreCase)
           )
           && not(path.Contains '"')
           && isMerged tree then
            TryRemoveWorktree tree

let absWorktreeDir =
    cloneDir.CombineDir(branchFolderName, checkExistence = false)

let worktreeAddCmd =
    match worktreeSource with
    | ExistingBranch remote ->
        sprintf
            "worktree add %s %s/%s"
            absWorktreeDir.FullPath
            remote
            branchName
    | NewBranch(Some(remote, branch)) ->
        // Fetch updates the remote-tracking ref, not the bare clone's HEAD.
        // Use that tip without making the base the new branch's upstream.
        sprintf
            "worktree add -b %s --no-track %s refs/remotes/%s/%s"
            branchName
            absWorktreeDir.FullPath
            remote
            branch
    | NewBranch None ->
        sprintf "worktree add -b %s %s" branchName absWorktreeDir.FullPath

Process
    .ExecDefault(sprintf "git -C %s %s" cloneDir.FullPath worktreeAddCmd)
    .UnwrapDefault(throwWhenWarnings = false)
|> ignore<string>

// If branch already existed, worktree was created from a remote tracking ref
// and is in detached HEAD state; create or reset the local branch to HEAD
// (which is the latest remote tracking ref), then switch to it
match worktreeSource with
| ExistingBranch _ ->
    let worktreeDir = cloneDir.CombineDir(branchFolderName)

    let fullCmd =
        sprintf "git -C %s checkout -B %s" worktreeDir.FullPath branchName

    Process
        .ExecDefault(fullCmd)
        .UnwrapDefault(throwWhenWarnings = false)
    |> ignore<string>

    Console.WriteLine(
        sprintf
            "Successfully created worktree '%s' from branch '%s' of repo '%s'"
            branchFolderName
            branchName
            initialState.RepoAndFolderName
    )
| NewBranch _ ->
    Console.WriteLine(
        sprintf
            "Successfully created worktree '%s' from base branch of repo '%s'"
            branchFolderName
            initialState.RepoAndFolderName
    )
