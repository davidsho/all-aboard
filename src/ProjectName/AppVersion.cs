namespace ProjectName;

public sealed record AppVersion(string Version)
{
    public static AppVersion Current { get; } =
        new(typeof(AppVersion).Assembly.GetName().Version!.ToString(fieldCount: 3));
}
