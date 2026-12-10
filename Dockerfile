# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/PayLink.Api/PayLink.Api.csproj src/PayLink.Api/
COPY src/PayLink.Application/PayLink.Application.csproj src/PayLink.Application/
COPY src/PayLink.Domain/PayLink.Domain.csproj src/PayLink.Domain/
COPY src/PayLink.Infrastructure/PayLink.Infrastructure.csproj src/PayLink.Infrastructure/
RUN dotnet restore src/PayLink.Api/PayLink.Api.csproj
COPY src/ src/
RUN dotnet publish src/PayLink.Api/PayLink.Api.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish/ .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "PayLink.Api.dll"]
