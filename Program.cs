using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.BProjects;
using Clayzor.Lib.Entities.MedicalTests;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls;
using Clayzor.Lib.Web.Controls.Components.Presence;
using Clayzor.Lib.Web.Controls.Services;
using Clayzor.Lib.Web.Controls.Themes;
using Clayzor.Lib.Web.Settings;
using Kesco.App.Web.Transactions.Components;
using Kesco.App.Web.Transactions.Services;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;
using MudBlazor.Services;

var configDirectory = Environment.GetEnvironmentVariable("CLAYZOR_CONFIG");
ClayCorporateCulture.Apply(configDirectory);
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddClayDeployment(builder.Environment.ContentRootPath, configDirectory)
    .AddEnvironmentVariables();
builder.Configuration.RequireConnection("DS_user");
builder.Configuration.RequireConnection("DS_doc");
builder.Configuration.RequireConnection("DS_person");
builder.Configuration.RequireConnection("DS_resource");
var claySettings = builder.Configuration.BindClaySettings();
builder.Services.AddSingleton(claySettings);
DapperColumnMapper.Initialize();
builder.Services.AddScoped<ClayErrorService>();
builder.Services.AddScoped<ISqlErrorHandler>(sp => sp.GetRequiredService<ClayErrorService>());
DbManager NamedDatabase(IServiceProvider scope, string name) =>
    new(builder.Configuration.RequireConnection(name), scope.GetRequiredService<ISqlErrorHandler>(),
        impersonationIdentityResolver: () => ClaySqlWindowsIdentity.ResolveAsync(scope));
builder.Services.AddScoped(sp => NamedDatabase(sp, "DS_doc"));
builder.Services.AddKeyedScoped<DbManager>("DS_user", (scope, _) => NamedDatabase(scope, "DS_user"));
builder.Services.AddKeyedScoped<DbManager>("DS_doc", (scope, _) => scope.GetRequiredService<DbManager>());
builder.Services.AddKeyedScoped<DbManager>("DS_person", (scope, _) => NamedDatabase(scope, "DS_person"));
builder.Services.AddKeyedScoped<DbManager>("DS_resource", (scope, _) => NamedDatabase(scope, "DS_resource"));
builder.Services.AddScoped<TransactionUserContext>();
builder.Services.AddScoped<TransactionDirectory>();
builder.Services.AddScoped(sp => new ProjectDirectory(
    sp.GetRequiredKeyedService<DbManager>("DS_person"), sp.GetRequiredKeyedService<DbManager>("DS_user")));
builder.Services.AddClayEntityPresence();
builder.Services.AddScoped<ClayDbReconnectService>();
builder.Services.AddScoped<ClayFormWindowService>();
builder.Services.AddScoped<ClaySelectAdvancedSearchService>();
builder.Services.AddSingleton<ClayDialogRegistry>();
var draftSettings = builder.Configuration.BindClayDraftSettings();
builder.Services.AddSingleton(draftSettings);
builder.Services.AddScoped<ClayDraftService>();
builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddAuthorization(options => options.FallbackPolicy = options.DefaultPolicy);
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddInventoryThemePreferences(async sp =>
    (await sp.GetRequiredService<AuthenticationStateProvider>().GetAuthenticationStateAsync()).User,
    sp => new ClayAppSettings { ConnectionString = sp.GetRequiredService<IConfiguration>().RequireConnection("DS_user") });
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddMudExtensions(cfg => cfg.WithDefaultDialogOptions(d =>
{
    d.DragMode = MudDialogDragMode.Simple;
    d.Animations = [];
    d.AnimateClose = false;
}));
builder.Services.AddHttpContextAccessor();
if (builder.Configuration["ClayKeys:Directory"] is { Length: > 0 } keys)
{
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(keys))
        .SetApplicationName("Kesco.App.Web.Transactions");
}
var app = builder.Build();
if (builder.Configuration["PathBase"] is { Length: > 0 } pathBase)
    app.UsePathBase(pathBase);
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}
app.UseHttpsRedirection();
app.UseClayStaticFiles();
app.UseAntiforgery();
app.UseAuthentication();
app.UseAuthorization();
if (draftSettings.Enabled)
    DraftKeyEndpoint.Map(app);
app.MapClayDialogResult();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
