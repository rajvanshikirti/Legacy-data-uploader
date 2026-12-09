
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

builder.Services.AddDbContext<FormOcrDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Default") ?? "Data Source=formocr.db"));

var dpBuilder = builder.Services.AddDataProtection();
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    Directory.CreateDirectory(keysPath);
    dpBuilder.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}
builder.Services.AddScoped<FieldDiscoveryService>();
builder.Services.AddHttpClient("IntegrationTarget", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient("ExternalSync", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<IIntegrationTargetAdapter, ConfiguredHttpTargetAdapter>();
builder.Services.AddScoped<IntegrationService>();
builder.Services.AddScoped<AnalyticsService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<PredictiveMaintenanceService>();
builder.Services.AddScoped<IDataSourceConnector, CsvExcelConnector>();
builder.Services.AddScoped<IDataSourceConnector, RestApiConnector>();
builder.Services.AddScoped<IDataSourceConnector, SqliteExternalConnector>();
builder.Services.AddScoped<OpcenterMesConnector>();
builder.Services.AddScoped<IDataSourceConnector>(sp => sp.GetRequiredService<OpcenterMesConnector>());
builder.Services.AddScoped<IDataSourceConnector>(_ => new UnsupportedEnterpriseConnector(
    "mes", "MES System Connector", "Connects to shop-floor Manufacturing Execution Systems.",
    "No MES vendor API endpoint or adapter credentials configured in this environment. Use 'Opcenter / MES Integration' or 'rest_api' once your MES exposes an HTTP/OData endpoint."));
builder.Services.AddScoped<IDataSourceConnector>(_ => new UnsupportedEnterpriseConnector(
    "erp", "ERP System Connector", "Connects to ERP production orders and maintenance work orders.",
    "No ERP RFC/OData SDK or credentials configured in this environment. Use 'rest_api' once your ERP exposes an HTTP/OData endpoint."));
builder.Services.AddScoped<IDataSourceConnector>(_ => new UnsupportedEnterpriseConnector(
    "scada", "SCADA System Connector", "Connects to SCADA alarms and machine downtime historians.",
    "No SCADA historian gateway or credentials configured in this environment."));
builder.Services.AddScoped<IDataSourceConnector>(_ => new UnsupportedEnterpriseConnector(
    "opc_ua", "OPC UA Server Connector", "Connects to live PLC/OPC UA nodes for machine state and counters.",
    "OPC UA client SDK (e.g., OPCFoundation.NetStandard.Opc.Ua) and PLC endpoint certificates are not installed in this environment."));
builder.Services.AddScoped<IDataSourceConnector>(_ => new UnsupportedEnterpriseConnector(
    "sql_server", "External SQL Server Connector", "Reads external SQL Server manufacturing databases.",
    "Microsoft.Data.SqlClient driver and connection credentials are not configured in this environment."));
builder.Services.AddScoped<DataSyncService>();
builder.Services.AddScoped<OpcenterIntegrationService>();
builder.Services.AddHostedService<SyncBackgroundService>();

builder.Services.AddHttpClient<IDocumentOcrEngine, PaddleOcrHttpClient>(c =>
{
    c.BaseAddress = new Uri(builder.Configuration["OcrService:BaseUrl"] ?? "http://127.0.0.1:8000");
    c.Timeout = TimeSpan.FromMinutes(5); // the default of 100s is too short for large or multi-page documents
});

var app = builder.Build();

// Creates formocr.db on first run and adds new registry tables on existing DBs
// without wiping existing FormRecords.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<FormOcrDbContext>();
    db.Database.EnsureCreated();
    db.EnsureRegistryTables();
}

// The frontend lives in wwwroot and is served from the same origin as the API,
// so it needs no CORS setup and no hardcoded port.
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();

app.Run();

/*
var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

var summaries = new[]
{
    "Freezing", "Bracing", "Chilly", "Cool", "Mild", "Warm", "Balmy", "Hot", "Sweltering", "Scorching"
};

app.MapGet("/weatherforecast", () =>
{
    var forecast =  Enumerable.Range(1, 5).Select(index =>
        new WeatherForecast
        (
            DateOnly.FromDateTime(DateTime.Now.AddDays(index)),
            Random.Shared.Next(-20, 55),
            summaries[Random.Shared.Next(summaries.Length)]
        ))
        .ToArray();
    return forecast;
})
.WithName("GetWeatherForecast");

app.Run();

record WeatherForecast(DateOnly Date, int TemperatureC, string? Summary)
{
    public int TemperatureF => 32 + (int)(TemperatureC / 0.5556);
}
*/