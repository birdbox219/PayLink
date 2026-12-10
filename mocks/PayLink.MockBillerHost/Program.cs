using PayLink.MockBillerHost;

var builder = WebApplication.CreateBuilder(args);
MockBillerRoutes.Configure(builder);
var app = builder.Build();
MockBillerRoutes.Map(app);
app.Run();
