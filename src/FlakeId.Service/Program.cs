using System.Reflection;
using FlakeId.Leasing;
using FlakeId.Service;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

var settings = builder.Configuration.GetSection("Flake").Get<ServiceSettings>() ?? new ServiceSettings();
builder.Services.AddSingleton<SqlLeaseStore>(_ => settings.CreateStore());
builder.Services.AddSingleton(services => new FlakeNode(
    services.GetRequiredService<SqlLeaseStore>(),
    settings.CreateLayout(),
    settings.CreateNodeOptions(),
    log: services.GetRequiredService<ILogger<FlakeNode>>()));
builder.Services.AddHostedService<NodeStarter>();
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false); // 400 in development too, not 500
builder.Services.AddExceptionHandler<RefusalHandler>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "FlakeID", Version = "v1" });
    options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml"));
});
if (settings.Lab)
{
    builder.Services.AddSingleton<Lab>();
    builder.Services.AddHostedService(services => services.GetRequiredService<Lab>());
}

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapIds();
if (settings.Lab)
{
    app.MapLab();
}

app.Run();

/// <summary>Visible to the tests.</summary>
public partial class Program;
