# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Pothole.sln ./
COPY src/Pothole.Api/Pothole.Api.csproj src/Pothole.Api/
COPY tests/Pothole.Api.Tests/Pothole.Api.Tests.csproj tests/Pothole.Api.Tests/
RUN dotnet restore
COPY . .
RUN dotnet test --no-restore -c Release \
 && dotnet publish src/Pothole.Api -c Release --no-restore -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true
COPY --from=build /app .
RUN mkdir -p /app/data/images && chown -R app:app /app/data
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Pothole.Api.dll"]
