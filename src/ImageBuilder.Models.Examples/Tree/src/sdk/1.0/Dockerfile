FROM registry.example.com/example/base:1.0 AS installer
RUN echo "sdk" > /sdk.txt

FROM registry.example.com/example/aspnet:1.0
COPY --from=installer /sdk.txt /sdk.txt
