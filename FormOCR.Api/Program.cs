
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

builder.Services.AddDbContext<FormOcrDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Default") ?? "Data Source=formocr.db"));

builder.Services.AddHttpClient<IDocumentOcrEngine, PaddleOcrHttpClient>(c =>
{
    c.BaseAddress = new Uri(builder.Configuration["OcrService:BaseUrl"] ?? "http://localhost:8000");
    c.Timeout = TimeSpan.FromMinutes(5); // the default of 100s is too short for large or multi-page documents
});

var app = builder.Build();

// Creates formocr.db on first run. If you change FormRecord later, delete the
// file (or switch to EF migrations) - EnsureCreated won't alter an existing schema.
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<FormOcrDbContext>().Database.EnsureCreated();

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