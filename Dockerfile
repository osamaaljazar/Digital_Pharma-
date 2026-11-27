FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["Digital_Pharma/Digital_Pharma.csproj", "Digital_Pharma/"]
RUN dotnet restore "Digital_Pharma/Digital_Pharma.csproj"

COPY . .
RUN dotnet publish "Digital_Pharma/Digital_Pharma.csproj" \
    --configuration Release \
    --output /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends weasyprint fonts-noto-core \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true \
    DOTNET_EnableDiagnostics=0 \
    VisitReports__WeasyPrintPath=/usr/bin/weasyprint

EXPOSE 8080

COPY --from=build /app/publish .
COPY docker-entrypoint.sh /usr/local/bin/digital-pharma-entrypoint
RUN sed -i 's/\r$//' /usr/local/bin/digital-pharma-entrypoint \
    && chmod 0755 /usr/local/bin/digital-pharma-entrypoint \
    && command -v setpriv

USER $APP_UID
RUN set -eu; report_test_dir=$(mktemp -d); \
    printf '<html lang="ar" dir="rtl"><meta charset="utf-8"><p>تقرير زيارة الطبيب</p></html>' > "$report_test_dir/sample.html"; \
    weasyprint "$report_test_dir/sample.html" "$report_test_dir/sample.pdf"; \
    test "$(head -c 5 "$report_test_dir/sample.pdf")" = '%PDF-'; \
    rm "$report_test_dir/sample.html" "$report_test_dir/sample.pdf"; \
    rmdir "$report_test_dir"
ENTRYPOINT ["/usr/local/bin/digital-pharma-entrypoint"]
