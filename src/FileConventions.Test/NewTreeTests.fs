namespace FileConventions.Test

open System.IO
open Fsdk
open NUnit.Framework

[<TestFixture>]
type NewTreeTests() =
    let WithClone test =
        let root = Directory.CreateTempSubdirectory()

        let run command =
            Process
                .ExecDefault(command, echo = Process.Echo.Off)
                .UnwrapDefault(throwWhenWarnings = false)
                .Trim()

        let git directory (args: string) =
            let path = Path.Combine(root.FullName, directory)
            run $"git -C \"{path}\" {args}"

        let clone = Path.Combine(root.FullName, "clone")

        let newTree(branch: string) =
            let script =
                Path.Combine(__SOURCE_DIRECTORY__, "../../scripts/newTree.fsx")

            run $"dotnet fsi \"{script}\" \"{clone}\" {branch}"
            |> ignore<string>

        try
            git "." "init --initial-branch=main source" |> ignore<string>
            git "source" "config user.name Test" |> ignore<string>
            git "source" "config user.email test@example.org" |> ignore<string>
            git "source" "commit --allow-empty --message=base" |> ignore<string>

            git "." "clone --bare --single-branch source clone/.bare"
            |> ignore<string>

            File.WriteAllText(Path.Combine(clone, ".git"), "gitdir: ./.bare\n")
            test git newTree
        finally
            root.Delete(true)

    [<Test>]
    member self.NewBranchStartsAtFetchedTipWithoutMovingExistingWorktree() =
        WithClone(fun git newTree ->
            git "clone" "worktree add main main" |> ignore<string>

            git "clone" "remote set-branches --add origin main"
            |> ignore<string>

            git "clone" "fetch origin" |> ignore<string>
            let original = git "clone/main" "rev-parse HEAD"

            git "source" "commit --allow-empty --message=latest"
            |> ignore<string>

            newTree "topic"

            let latest = git "source" "rev-parse main"
            let branch = git "clone/topic" "branch --show-current"
            Assert.That(branch, Is.EqualTo "topic")
            Assert.That(git "clone/topic" "rev-parse HEAD", Is.EqualTo latest)
            Assert.That(git "clone/main" "rev-parse HEAD", Is.EqualTo original)

            let upstream =
                git "clone" "for-each-ref --format=%(upstream) refs/heads/topic"

            Assert.That(upstream, Is.Empty)
        )

    [<Test>]
    member self.NewBranchUsesCurrentDefaultOfPreferredRemote() =
        WithClone(fun git newTree ->
            git "." "clone --bare source fork" |> ignore<string>
            git "clone" "remote rename origin upstream" |> ignore<string>
            git "clone" "remote add origin ../fork" |> ignore<string>
            git "source" "branch --move master" |> ignore<string>

            git "source" "commit --allow-empty --message=latest"
            |> ignore<string>

            newTree "topic"

            let latest = git "source" "rev-parse master"
            Assert.That(git "clone/topic" "rev-parse HEAD", Is.EqualTo latest)
        )

    [<TestCase("main")>]
    [<TestCase("master")>]
    [<TestCase("trunk")>]
    [<TestCase("stable")>]
    member self.RemoveMergedWorktreesBeforeReusingTheirPaths(target: string) =
        WithClone(fun git newTree ->
            git "clone" "remote set-branches --add origin main"
            |> ignore<string>

            git "clone" "fetch origin" |> ignore<string>
            git "source" "switch --create feature/done" |> ignore<string>
            git "source" "commit --allow-empty --message=done" |> ignore<string>

            git "clone" "fetch origin feature/done:feature/done"
            |> ignore<string>

            git "clone" "worktree add next feature/done" |> ignore<string>

            git "clone" "worktree add -b other \"old path\" feature/done"
            |> ignore<string>

            let oldPath = git "clone/old path" "rev-parse --show-toplevel"
            let doneTip = git "source" "rev-parse HEAD"
            git "source" "switch main" |> ignore<string>

            if target <> "main" then
                git "source" $"branch --move {target}" |> ignore<string>

            git "source" "merge --no-ff --message=merged feature/done"
            |> ignore<string>

            git "source" "branch --delete feature/done" |> ignore<string>
            git "source" "branch next" |> ignore<string>
            newTree "next"

            Assert.That(
                git "clone/next" "branch --show-current",
                Is.EqualTo "next"
            )

            Assert.That(Directory.Exists oldPath, Is.False)
            let trees = git "clone" "worktree list --porcelain"
            Assert.That(trees, Does.Not.Contain "branch refs/heads/other")

            Assert.That(
                git "clone" "rev-parse feature/done",
                Is.EqualTo doneTip
            )
        )

    [<Test>]
    member self.DoNotCleanUpBasedOnMergesInAFork() =
        WithClone(fun git newTree ->
            git "." "clone --bare source upstream" |> ignore<string>
            git "clone" "remote add upstream ../upstream" |> ignore<string>
            git "source" "commit --allow-empty --message=fork" |> ignore<string>
            git "clone" "fetch origin main:topic" |> ignore<string>
            git "clone" "worktree add topic topic" |> ignore<string>
            git "clone" "worktree add -b done done main" |> ignore<string>

            newTree "next"

            let trees = git "clone" "worktree list --porcelain"
            Assert.That(trees, Does.Contain "branch refs/heads/topic")
            Assert.That(trees, Does.Not.Contain "branch refs/heads/done")
        )

    [<Test>]
    member self.IgnoreStaleMainWhenNoMergeTargetExists() =
        WithClone(fun git newTree ->
            git "clone" "worktree add -b topic topic main" |> ignore<string>

            git "clone" "update-ref refs/remotes/origin/main main"
            |> ignore<string>

            git "source" "branch --move develop" |> ignore<string>

            newTree "next"

            let trees = git "clone" "worktree list --porcelain"
            Assert.That(trees, Does.Contain "branch refs/heads/topic")
            Assert.That(trees, Does.Contain "branch refs/heads/next")
        )

    [<Test>]
    member self.KeepWorktreesWithLocalWorkAndProtectedCheckouts() =
        WithClone(fun git newTree ->
            git "clone" "worktree add main main" |> ignore<string>
            git "clone" "worktree add --detach detached main" |> ignore<string>

            let branches =
                [
                    "master"
                    "trunk"
                    "stable"
                    "local"
                    "locked"
                    "dirty"
                    "staged"
                    "ignored"
                ]

            for branch in branches do
                git "clone" $"worktree add -b {branch} {branch} main"
                |> ignore<string>

            git "clone" "worktree lock locked" |> ignore<string>
            git "clone" "config user.name Test" |> ignore<string>
            git "clone" "config user.email test@example.org" |> ignore<string>

            git "clone/local" "commit --allow-empty --message=local"
            |> ignore<string>

            let writeFile branch name contents =
                let path = git $"clone/{branch}" "rev-parse --show-toplevel"
                File.WriteAllText(Path.Combine(path, name), contents)

            git "clone" "config status.showUntrackedFiles no" |> ignore<string>
            writeFile "dirty" "notes" "unfinished"
            writeFile "staged" "notes" "unfinished"
            git "clone/staged" "add notes" |> ignore<string>
            writeFile "ignored" ".env" "local settings"
            let gitDir = git "clone" "rev-parse --absolute-git-dir"
            File.AppendAllText(Path.Combine(gitDir, "info/exclude"), "\n.env\n")

            newTree "next"

            let trees = git "clone" "worktree list --porcelain"
            Assert.That(trees, Does.Contain "detached")

            for branch in "main" :: "next" :: branches do
                Assert.That(trees, Does.Contain $"branch refs/heads/{branch}")
        )

    [<Test>]
    member self.PruneDeletedBranchBeforeFetchingNestedBranch() =
        WithClone(fun git newTree ->
            git "." "clone --bare source fork" |> ignore<string>
            git "fork" "branch fix" |> ignore<string>
            git "clone" "remote add --track fix fork ../fork" |> ignore<string>
            git "clone" "fetch fork" |> ignore<string>
            git "fork" "branch --delete fix" |> ignore<string>
            git "fork" "branch fix/sub" |> ignore<string>

            newTree "fix/sub"

            let refs =
                git
                    "clone"
                    "for-each-ref --format=%(refname) refs/remotes/fork/fix"

            Assert.That(refs, Is.EqualTo "refs/remotes/fork/fix/sub")
        )

    [<TestCase(false)>]
    [<TestCase(true)>]
    member self.KeepDifferentlyNamedUpstreamOnItsOwnRemote(dropMapping: bool) =
        WithClone(fun git newTree ->
            git "source" "switch --create release" |> ignore<string>

            git "clone" "remote set-branches --add origin release"
            |> ignore<string>

            git "clone" "fetch origin" |> ignore<string>

            git "clone" "worktree add -b live --track live origin/release"
            |> ignore<string>

            if dropMapping then
                git "clone" "remote set-branches origin main" |> ignore<string>

            git "clone" "remote add fork ../source" |> ignore<string>

            git "source" "commit --allow-empty --message=update"
            |> ignore<string>

            newTree "topic"

            let upstream = git "clone/live" "rev-parse --abbrev-ref @{upstream}"
            Assert.That(upstream, Is.EqualTo "origin/release")
            let latest = git "source" "rev-parse release"

            Assert.That(
                git "clone/live" "rev-parse @{upstream}",
                Is.EqualTo latest
            )

            let forkRefs = git "clone" "config --get-all remote.fork.fetch"
            Assert.That(forkRefs, Does.Not.Contain "release")
        )

    [<TestCase(false)>]
    [<TestCase(true)>]
    member self.SkipEmptyRemoteEvenWhenItIsTheOnlyRemote(onlyRemote: bool) =
        WithClone(fun git newTree ->
            git "." "init --bare empty" |> ignore<string>
            git "clone" "remote add empty ../empty" |> ignore<string>

            if onlyRemote then
                git "clone" "remote remove origin" |> ignore<string>

            newTree "topic"

            let config = git "clone" "config --local --list"
            Assert.That(config, Does.Not.Contain "remote.empty.fetch")
            let branch = git "clone/topic" "branch --show-current"
            Assert.That(branch, Is.EqualTo "topic")

            if not onlyRemote then
                let fetched = git "clone" "rev-parse --verify origin/main"
                Assert.That(fetched, Is.EqualTo(git "source" "rev-parse main"))
        )

    [<Test>]
    member self.ChoosePreferredRemoteOnlyForExactBranchNames() =
        WithClone(fun git newTree ->
            git "source" "branch topic" |> ignore<string>
            git "source" "branch other/topic" |> ignore<string>
            git "." "clone --bare source upstream" |> ignore<string>
            git "upstream" "branch --delete topic" |> ignore<string>
            git "clone" "remote add upstream ../upstream" |> ignore<string>
            git "source" "switch topic" |> ignore<string>

            git "source" "commit --allow-empty --message=latest"
            |> ignore<string>

            newTree "topic"

            let expected = git "source" "rev-parse topic"
            Assert.That(git "clone/topic" "rev-parse HEAD", Is.EqualTo expected)
            let refs = git "clone" "config --get-all remote.upstream.fetch"
            Assert.That(refs, Does.Not.Contain "topic")
        )
