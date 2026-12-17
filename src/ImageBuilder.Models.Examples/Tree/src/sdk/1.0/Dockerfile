FROM mcr.microsoft.com/example/base:1.0-${TARGETARCH} AS installer
RUN echo "sdk" > /sdk.txt

FROM mcr.microsoft.com/example/aspnet:1.0-${TARGETARCH}
COPY --from=installer /sdk.txt /sdk.txt
