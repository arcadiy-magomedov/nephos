FROM python:3.12.12-slim@sha256:f3fa41d74a768c2fce8016b98c191ae8c1bacd8f1152870a3f9f87d350920b7c AS codecs
WORKDIR /build
RUN apt-get update -qq && apt-get install -y --no-install-recommends \
    cmake g++ make pkg-config ca-certificates && rm -rf /var/lib/apt/lists/*
RUN pip install --no-cache-dir setuptools==80.9.0 wheel==0.45.1
COPY face-inference/build_heif.py face-inference/heif-native.json ./
RUN python build_heif.py

FROM codecs AS vips
RUN apt-get update -qq && apt-get install -y --no-install-recommends \
    curl xz-utils meson ninja-build libglib2.0-dev libexpat1-dev libjpeg62-turbo-dev \
    libpng-dev libwebp-dev liblcms2-dev libexif-dev libhwy-dev
ENV PKG_CONFIG_PATH=/build/native/lib/pkgconfig LD_LIBRARY_PATH=/build/native/lib
RUN curl -fsSL --retry 3 https://github.com/libvips/libvips/releases/download/v8.18.8/vips-8.18.8.tar.xz -o vips.tar.xz \
    && echo '7871fc98498d90879d866b7de46cb52209dc859de7662dd6f596e7b0ff95014b  vips.tar.xz' | sha256sum -c - \
    && tar xf vips.tar.xz \
    && meson setup vips-build vips-8.18.8 --prefix=/opt/vips --libdir=lib --buildtype=release \
        -Dauto_features=disabled -Dcplusplus=false -Dexamples=false \
        -Djpeg=enabled -Dpng=enabled -Dwebp=enabled -Dheif=enabled -Dlcms=enabled \
        -Dexif=enabled -Dhighway=enabled -Dzlib=enabled \
    && meson compile -C vips-build -j 3 && meson install -C vips-build \
    && cp vips-8.18.8/LICENSE /opt/vips/share/ && mv vips.tar.xz /opt/vips/share/vips-8.18.8.tar.xz

FROM mcr.microsoft.com/dotnet/sdk:10.0.400 AS renderer-build
RUN apt-get update -qq && apt-get install -y --no-install-recommends clang zlib1g-dev
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Nephos.Renderer/*.csproj src/Nephos.Renderer/packages.lock.json src/Nephos.Renderer/
RUN dotnet restore src/Nephos.Renderer --locked-mode
COPY src/Nephos.Renderer/*.cs src/Nephos.Renderer/
COPY src/Nephos.ServiceDefaults/Preview*.cs src/Nephos.ServiceDefaults/
RUN dotnet publish src/Nephos.Renderer -c Release --no-restore -o /out \
    && curl -fsSL --retry 3 https://raw.githubusercontent.com/kleisauke/net-vips/v3.2.0/LICENSE -o /out/NetVips-LICENSE \
    && echo '09bb70dd6cad26d0b4e5a69d129e9d30c192cd79db3b88ee8c1b347a1740909f  /out/NetVips-LICENSE' | sha256sum -c -

FROM debian:trixie-slim@sha256:353279db7fe205451ab3aaf24621c31ce51c344b72fc8a1e9e8003dc03833747 AS renderer
RUN apt-get update -qq && apt-get install -y --no-install-recommends \
    libglib2.0-0t64 libexpat1 libjpeg62-turbo libpng16-16t64 libwebp7 libwebpdemux2 \
    libwebpmux3 liblcms2-2 libexif12 libhwy1t64 curl && rm -rf /var/lib/apt/lists/*
COPY --from=codecs /build/native /opt/heif
COPY --from=vips /opt/vips /opt/vips
COPY face-inference/build_heif.py face-inference/heif-native.json face-inference/Dockerfile /app/
COPY --from=renderer-build /out/Nephos.Renderer /out/NetVips-LICENSE /app/
ENV LD_LIBRARY_PATH=/opt/vips/lib:/opt/heif/lib DOTNET_PROCESSOR_COUNT=1
USER 65534:65534
EXPOSE 8091
ENTRYPOINT ["/app/Nephos.Renderer"]

FROM python:3.12.12-slim@sha256:f3fa41d74a768c2fce8016b98c191ae8c1bacd8f1152870a3f9f87d350920b7c AS image-tools
WORKDIR /app
COPY --from=codecs /build/native /opt/heif
COPY --from=codecs /build/wheels /wheels
ENV LD_LIBRARY_PATH=/opt/heif/lib
COPY face-inference/requirements.txt .
RUN pip install --no-cache-dir --no-deps /wheels/*.whl && \
    pip install --no-cache-dir --only-binary=:all: -r requirements.txt && rm -rf /wheels
COPY face-inference/ .
RUN python -c "import pillow_heif; i=pillow_heif.libheif_info(); print(i); \
    assert set(i['decoders']) == {'libde265'}; assert not i['HEIF']; \
    assert not (set(i['encoders']) - {'mask'})"
USER 65534:65534
ENV OPENBLAS_NUM_THREADS=1 OMP_NUM_THREADS=1 PYTHONDONTWRITEBYTECODE=1

FROM python:3.12.12-slim@sha256:f3fa41d74a768c2fce8016b98c191ae8c1bacd8f1152870a3f9f87d350920b7c AS model-builder
WORKDIR /export
COPY face-inference/requirements-export.txt ./
RUN pip install --no-cache-dir --extra-index-url https://download.pytorch.org/whl/cpu \
    -r requirements-export.txt
COPY face-inference/models.json face-inference/cvlface_arch.py face-inference/download_models.py ./
COPY face-inference/licenses /opt/models/licenses
RUN python download_models.py

FROM image-tools AS inference
USER root
COPY face-inference/requirements-inference.txt ./
RUN pip install --no-cache-dir --only-binary=:all: -r requirements-inference.txt
COPY --from=model-builder /export/models /app/models
COPY --from=model-builder /opt/models/licenses /opt/models/licenses
USER 65534:65534
ENV WORKER_MEMORY_MB=2200
EXPOSE 8090
CMD ["python", "server.py"]
