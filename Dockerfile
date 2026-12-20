FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props global.json TeamSlopworks.slnx ./
COPY src/TeamSlopworks.Domain/TeamSlopworks.Domain.csproj src/TeamSlopworks.Domain/
COPY src/TeamSlopworks.Application/TeamSlopworks.Application.csproj src/TeamSlopworks.Application/
COPY src/TeamSlopworks.Infrastructure/TeamSlopworks.Infrastructure.csproj src/TeamSlopworks.Infrastructure/
COPY src/TeamSlopworks.Api/TeamSlopworks.Api.csproj src/TeamSlopworks.Api/

RUN dotnet restore src/TeamSlopworks.Api/TeamSlopworks.Api.csproj

COPY src/ src/
RUN dotnet publish src/TeamSlopworks.Api/TeamSlopworks.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN mkdir -p /app/data/files && chown -R app:app /app/data
COPY --from=build /app/publish ./

USER app
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "TeamSlopworks.Api.dll"]
