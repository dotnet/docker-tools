ARG TARGETARCH
FROM registry.example.com/example/base:1.0-${TARGETARCH} AS installer
RUN echo "sdk" > /sdk.txt

FROM registry.example.com/example/aspnet:1.0-${TARGETARCH}
COPY --from=installer /sdk.txt /sdk.txt
