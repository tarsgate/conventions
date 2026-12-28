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
