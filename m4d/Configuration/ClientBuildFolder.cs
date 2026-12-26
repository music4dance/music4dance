namespace m4d.Configuration;

/// <summary>
/// The folder the Vite client build writes to (wwwroot/vclient). It's gitignored, so a fresh
/// checkout without a client build doesn't have it, and Vite.AspNetCore's IViteManifest throws on
/// the first rendered page when it's missing. Startup creates it for that case (the ".NET SDK
/// only" path in contributor-test-environments.md).
/// </summary>
public static class ClientBuildFolder
{
    /// <summary>
    /// Creates <paramref name="path"/> when it's missing. When it can't be created, as on a
    /// read-only Run From Package mount, throws with a message that names the real problem: the
    /// deploy package was published without the client build. On 2026-12-26 a package like that
    /// crash-looped production with only "Read-only file system" in the log.
    /// </summary>
    public static void Ensure(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        try
        {
            _ = Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The client build folder '{path}' is missing and can't be created ({ex.Message}). "
                + "The deploy package was published without the client build: run `yarn build` in "
                + "m4d/ClientApp before `dotnet publish`, then redeploy.", ex);
        }
    }
}
