# Build
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY src/FlakeId.Core/FlakeId.Core.csproj src/FlakeId.Core/
COPY src/FlakeId.Leasing/FlakeId.Leasing.csproj src/FlakeId.Leasing/
COPY src/FlakeId.Service/FlakeId.Service.csproj src/FlakeId.Service/
RUN dotnet restore src/FlakeId.Service/FlakeId.Service.csproj
COPY src/ src/
RUN dotnet publish src/FlakeId.Service/FlakeId.Service.csproj -c Release -o /app --no-restore

# Run
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
# Lease files go here when no PostgreSQL is configured. Keep this folder: losing it can repeat IDs.
RUN mkdir data && chown app data
VOLUME /app/data
# Listens on every interface; appsettings.json only names localhost.
ENV URLS=http://+:8080
EXPOSE 8080
USER app
# The image has no curl. Bash can open a connection by itself.
HEALTHCHECK --interval=5s --timeout=4s --start-period=20s --retries=5 CMD ["bash", "-c", \
  "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.0\\r\\n\\r\\n' >&3 && head -n 1 <&3 | grep -q ' 200 '"]
ENTRYPOINT ["dotnet", "FlakeId.Service.dll"]
