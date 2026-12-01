# Native AOT Linux cross-toolchain. Both base images are pinned by the caller.
ARG CROSS_IMAGE
ARG SDK_IMAGE

FROM ${SDK_IMAGE} AS sdk

FROM ${CROSS_IMAGE}
COPY --from=sdk /usr/share/dotnet /usr/share/dotnet
RUN ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet \
    && dotnet --version
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
