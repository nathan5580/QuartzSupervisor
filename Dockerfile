FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props LICENSE ./
COPY Libraries ./Libraries
RUN dotnet publish Libraries/QuartzSupervisor.Tool -c Release -p:UseAppHost=false -o /viewer

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1@sha256:7307feb1b08419ff3d001b9f0280fbc090f5ec31f8de3caddac5b460e9e284a9
WORKDIR /app
COPY --from=build /viewer/ ./
COPY LICENSE ./
ENV QS_CONTAINER=true HOME=/tmp
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "QuartzSupervisor.Tool.dll"]
