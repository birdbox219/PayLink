# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src/PayLink.Api
COPY src/PayLink.Api/PayLink.Api.csproj .
RUN dotnet restore PayLink.Api.csproj
COPY src/PayLink.Api/ .
RUN dotnet publish PayLink.Api.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish/ .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "PayLink.Api.dll"]
