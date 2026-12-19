namespace AgentWorkflow.Tests;

// Test cleanup: a child process may still hold a file or its working directory for a moment (Windows lock), so retry until a deadline and then leave the folder. Cleanup never fails a test.
internal static class TempFolder
{
    public static void Delete(string path, TimeSpan? deadline = null)
    {
        var until = DateTime.UtcNow + (deadline ?? TimeSpan.FromSeconds(30));
        while (Directory.Exists(path))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= until)
                {
                    return;
                }

                Thread.Sleep(100);
            }
        }
    }
}
