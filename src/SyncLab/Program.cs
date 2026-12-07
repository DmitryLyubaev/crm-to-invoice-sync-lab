namespace SyncLab;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is not ["demo"])
        {
            Console.Error.WriteLine("Usage: dotnet run --project src/SyncLab -- demo");
            return 2;
        }

        try
        {
            return await Walkthrough.RunAsync(Console.In, Console.Out);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Demo stopped: {ex.Message}");
            return 1;
        }
    }
}
