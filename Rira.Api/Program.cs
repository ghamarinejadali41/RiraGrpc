using Microsoft.EntityFrameworkCore;
using Rira.Api.Data;
using Rira.Api.Services;
using Rira.Api.Interceptors;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddGrpc(options => options.Interceptors.Add<ExceptionInterceptor>());
builder.Services.AddDbContext<PersonDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Database")));
var app = builder.Build();
app.MapGrpcService<PersonGrpcService>();
app.Run();

public partial class Program;
