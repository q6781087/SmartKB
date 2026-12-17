FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props NuGet.Config ./
COPY src/SmartKB.Abstractions/SmartKB.Abstractions.csproj src/SmartKB.Abstractions/
COPY src/SmartKB.Domain/SmartKB.Domain.csproj src/SmartKB.Domain/
COPY src/SmartKB.Infrastructure/SmartKB.Infrastructure.csproj src/SmartKB.Infrastructure/
COPY src/SmartKB.Application/SmartKB.Application.csproj src/SmartKB.Application/
COPY src/SmartKB.Migrations/SmartKB.Migrations.csproj src/SmartKB.Migrations/
RUN dotnet restore src/SmartKB.Migrations/SmartKB.Migrations.csproj
COPY src/ src/
RUN dotnet publish src/SmartKB.Migrations -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "SmartKB.Migrations.dll"]
