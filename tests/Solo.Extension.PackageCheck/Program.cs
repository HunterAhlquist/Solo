namespace Solo.Extension.PackageCheck;

// A class with a name, not top-level statements: those would make a public
// type called Program, and Solo.Api.Tests, which references this project for
// its tests, already has Solo.Api's.
internal static class Cli
{
    // dotnet run --project tests/Solo.Extension.PackageCheck -- <package.zip>...
    //
    // Exit 0 when every package named is one a server could install, 1 when
    // one is not, and 2 when there was nothing to check: a run that was handed
    // no package has not shown that the packages are sound.
    //
    // "Could install" is all a package can show by itself. Whether a server
    // is offered it depends on the version that server runs: it has to be
    // below this one. That is asked where the last release's versions are
    // known, when the release is assembled (build/release-manifest.mjs).
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("::error::No extension package was given to check.");
            Console.Error.WriteLine("usage: dotnet run --project tests/Solo.Extension.PackageCheck -- <package.zip>...");
            return 2;
        }

        var failed = false;
        foreach (var path in args)
        {
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"::error::{path} is not a file, so no package was checked for it.");
                failed = true;
                continue;
            }

            var problems = InstallableUpdate.Problems(path);
            foreach (var problem in problems)
            {
                Console.Error.WriteLine($"::error::{Path.GetFileName(path)} is not a package a server could install: {problem}.");
            }

            if (problems.Count == 0)
            {
                Console.WriteLine(
                    $"{Path.GetFileName(path)} loads, and its version is one the updater can read. " +
                    "A server is offered it only if it runs a lower version.");
            }

            failed |= problems.Count > 0;
        }

        return failed ? 1 : 0;
    }
}
