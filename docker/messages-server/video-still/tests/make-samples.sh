#!/bin/sh
# Makes the sample videos in samples/, which are committed: drawn shapes, no camera and no person. Only to change them;
# the image's build uses the committed files. From this folder:
#
#   docker run --rm -v "$PWD:/tests" alpine:3.25 sh -c 'apk add --no-cache ffmpeg && sh /tests/make-samples.sh'
#
# Shown the right way up, each is red, green, blue and white in its four quarters, left to right and top to bottom, after
# a fifth of a second of black.
set -eu
out=$(dirname "$0")/samples
mkdir -p "$out"

quarters() { # width height
    echo "color=red:s=$1x$2:r=10:d=4,drawbox=x=iw/2:y=0:w=iw/2:h=ih/2:color=lime:t=fill,drawbox=x=0:y=ih/2:w=iw/2:h=ih/2:color=blue:t=fill,drawbox=x=iw/2:y=ih/2:w=iw/2:h=ih/2:color=white:t=fill,drawbox=x=0:y=0:w=iw:h=ih:color=black:t=fill:enable='lt(t,0.2)'"
}
make() { ffmpeg -hide_banner -loglevel error -y -bitexact "$@"; }
# A turned copy: the pixels lie on their side and the file says how far to turn them, as a phone held upright records.
turned() { # degrees file
    make -display_rotation "$1" -i "$out/flat.$2" -c copy -map_metadata -1 "$out/$2"
    rm "$out/flat.$2"
}

make -f lavfi -i "$(quarters 720 1280)" -vf transpose=cclock -c:v libx264 -preset veryslow -crf 30 -pix_fmt yuv420p "$out/flat.h264-turned.mp4"
turned -90 h264-turned.mp4
make -f lavfi -i "$(quarters 1920 1080)" -c:v libx265 -preset slow -crf 32 -pix_fmt yuv420p -tag:v hvc1 -x265-params log-level=none:info=0 "$out/hevc.mov"
# An iPhone's HDR: 10 bits, BT.2020 colors and HLG.
make -f lavfi -i "$(quarters 1080 1920)" -vf "transpose=clock,scale=out_color_matrix=bt2020nc,format=yuv420p10le" -c:v libx265 -preset slow -crf 32 -tag:v hvc1 \
    -x265-params log-level=none:info=0:colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc \
    -color_primaries bt2020 -color_trc arib-std-b67 -colorspace bt2020nc "$out/flat.hevc-hdr-turned.mov"
turned 90 hevc-hdr-turned.mov
# What older phones put in an MMS.
make -f lavfi -i "$(quarters 176 144)" -vf setsar=12/11 -c:v h263 -b:v 64k "$out/h263.3gp"
make -f lavfi -i "$(quarters 320 240)" -c:v mpeg4 -q:v 12 "$out/mpeg4.3gp"
# As a camcorder records: each frame two halves taken a moment apart.
make -f lavfi -i "$(quarters 1920 1080)" -c:v libx264 -preset veryslow -crf 30 -pix_fmt yuv420p -x264-params "interlaced=1:tff=1" "$out/interlaced.mp4"
# One flat picture of 16384 by 8192, small as a file and 200 MB as a picture.
make -f lavfi -i "color=gray:s=16384x8192:r=1:d=1" -c:v libx264 -preset ultrafast -crf 51 -pix_fmt yuv420p -x264-params "cabac=1" "$out/huge.mp4"
# Sound alone.
make -f lavfi -i "sine=d=1" -c:a aac -b:a 16k "$out/sound.mp4"
ls -l "$out"
