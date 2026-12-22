FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props NuGet.Config ./
COPY src/SmartKB.Abstractions/SmartKB.Abstractions.csproj src/SmartKB.Abstractions/
COPY src/SmartKB.Infrastructure/SmartKB.Infrastructure.csproj src/SmartKB.Infrastructure/
COPY src/SmartKB.Application/SmartKB.Application.csproj src/SmartKB.Application/
COPY src/SmartKB.DbMigrator/SmartKB.DbMigrator.csproj src/SmartKB.DbMigrator/
RUN dotnet restore src/SmartKB.DbMigrator/SmartKB.DbMigrator.csproj
COPY src/ src/
RUN dotnet publish src/SmartKB.DbMigrator -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "SmartKB.DbMigrator.dll"]
