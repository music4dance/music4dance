using System.Reflection;

namespace m4d.Utilities;

/// <summary>
/// The commit this build was made from: the part of the assembly's informational version after
/// the '+', which the SDK takes from SourceRevisionId. The deploy pipeline passes
/// <c>SourceRevisionId=$(Build.SourceVersion)</c> to publish, and its smoke test waits until
/// /api/health reports that commit, so it can't take a reply from the container that was running
/// before the deploy for the new build. Null when the build carries no revision.
/// </summary>
public static class BuildInfo
{
    public static string Commit { get; } = FromInformationalVersion(
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static string FromInformationalVersion(string informationalVersion)
    {
        var plus = informationalVersion?.IndexOf('+') ?? -1;
        return plus < 0 || plus == informationalVersion.Length - 1 ? null : informationalVersion[(plus + 1)..];
    }
}
