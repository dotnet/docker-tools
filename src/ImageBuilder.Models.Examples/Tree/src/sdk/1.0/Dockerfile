ARG PUBLISH_REGISTRY=mcr.microsoft.com
ARG REPO_PREFIX=

FROM ${PUBLISH_REGISTRY}/${REPO_PREFIX}example/base:1.0-${TARGETARCH} AS installer
RUN echo "sdk" > /sdk.txt

FROM ${PUBLISH_REGISTRY}/${REPO_PREFIX}example/aspnet:1.0-${TARGETARCH}
COPY --from=installer /sdk.txt /sdk.txt
