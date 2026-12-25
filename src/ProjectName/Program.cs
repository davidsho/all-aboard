using ProjectName;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/version", () => AppVersion.Current);

await app.RunAsync();
