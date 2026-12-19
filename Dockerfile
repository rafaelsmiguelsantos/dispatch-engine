FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /source
COPY . .
RUN dotnet publish src/Dispatch.Host -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine
WORKDIR /app
COPY --from=build /app .
# The default settings only listen on localhost, which inside a container nobody can reach.
ENV Kestrel__Endpoints__Http__Url=http://0.0.0.0:5080 \
    Kestrel__Endpoints__Grpc__Url=http://0.0.0.0:5081
EXPOSE 5080 5081
HEALTHCHECK --interval=2s --retries=15 CMD wget -q --spider http://127.0.0.1:5080/health
USER $APP_UID
ENTRYPOINT ["dotnet", "Dispatch.Host.dll"]
