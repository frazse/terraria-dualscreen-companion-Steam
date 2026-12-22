#include "item_icons.h"

#include <QFile>
#include <QDataStream>
#include <QtEndian>
#include <archive.h>
#include <archive_entry.h>
#include <memory>

namespace {
constexpr int frameSize = 32768;
constexpr int maxSize = 4 * 1024 * 1024;

QByteArray decompress(const QByteArray &xnb)
{
    if (xnb.size() < 14) return {};
    const auto size = qFromLittleEndian<quint32>(xnb.constData() + 10);
    if (!size || size > maxSize) return {};

    // XNA's 64 KiB-window LZX frames can be read by libarchive's CAB reader.
    // Reframe the compressed blocks in memory without touching game files.
    QByteArray blocks;
    QDataStream block(&blocks, QIODevice::WriteOnly);
    block.setByteOrder(QDataStream::LittleEndian);
    quint16 frames = 0;
    qsizetype offset = 14;
    quint32 remaining = size;
    while (remaining) {
        if (offset + 2 > xnb.size()) return {};
        quint16 output = frameSize;
        if (uchar(xnb[offset]) == 0xff) {
            if (offset + 5 > xnb.size()) return {};
            output = qFromBigEndian<quint16>(xnb.constData() + offset + 1);
            offset += 3;
        }
        const auto length = qFromBigEndian<quint16>(xnb.constData() + offset);
        offset += 2;
        if (!length || output != qMin<quint32>(frameSize, remaining) || offset + length > xnb.size())
            return {};
        block << quint32(0) << length << output;
        block.writeRawData(xnb.constData() + offset, length);
        offset += length;
        remaining -= output;
        ++frames;
    }
    const QByteArray filename("texture\0", 8);
    const quint32 dataOffset = 44 + 16 + filename.size();
    QByteArray cabinet;
    QDataStream cab(&cabinet, QIODevice::WriteOnly);
    cab.setByteOrder(QDataStream::LittleEndian);
    cab.writeRawData("MSCF", 4);
    cab << quint32(0) << quint32(dataOffset + blocks.size()) << quint32(0)
        << quint32(44) << quint32(0) << quint8(3) << quint8(1)
        << quint16(1) << quint16(1) << quint16(0) << quint16(0) << quint16(0)
        << dataOffset << frames << quint16(0x1003)
        << size << quint32(0) << quint16(0) << quint16(0) << quint16(0) << quint16(0);
    cab.writeRawData(filename.constData(), filename.size());
    cab.writeRawData(blocks.constData(), blocks.size());

    std::unique_ptr<archive, decltype(&archive_read_free)> reader(archive_read_new(), archive_read_free);
    if (!reader || archive_read_support_format_cab(reader.get()) != ARCHIVE_OK ||
        archive_read_open_memory(reader.get(), cabinet.constData(), cabinet.size()) != ARCHIVE_OK)
        return {};
    archive_entry *entry = nullptr;
    if (archive_read_next_header(reader.get(), &entry) != ARCHIVE_OK) return {};
    QByteArray pixels(size, Qt::Uninitialized);
    qsizetype written = 0;
    while (written < pixels.size()) {
        auto count = archive_read_data(reader.get(), pixels.data() + written, pixels.size() - written);
        if (count <= 0) return {};
        written += count;
    }
    return pixels;
}

int readIndex(QDataStream &stream)
{
    quint32 value = 0;
    for (int shift = 0; shift < 28; shift += 7) {
        quint8 byte = 0;
        stream >> byte;
        if (stream.status() != QDataStream::Ok) return -1;
        value |= quint32(byte & 0x7f) << shift;
        if (!(byte & 0x80)) return int(value);
    }
    return -1;
}
}

QImage readTerrariaTexture(const QString &path)
{
    QFile file(path);
    if (!file.open(QIODevice::ReadOnly) || file.size() < 10 || file.size() > maxSize) return {};
    const QByteArray xnb = file.readAll();
    if (!xnb.startsWith("XNBw") || xnb[4] != 5 ||
        qFromLittleEndian<quint32>(xnb.constData() + 6) != quint32(xnb.size()))
        return {};
    const int compression = uchar(xnb[5]) & 0xc0;
    if (compression && compression != 0x80) return {};
    const QByteArray data = compression ? decompress(xnb) : xnb.mid(10);
    QDataStream in(data);
    in.setByteOrder(QDataStream::LittleEndian);
    if (readIndex(in) != 1) return {};
    const int nameLength = readIndex(in);
    if (nameLength < 1 || nameLength > 512) return {};
    QByteArray name(nameLength, Qt::Uninitialized);
    if (in.readRawData(name.data(), nameLength) != nameLength ||
        !name.startsWith("Microsoft.Xna.Framework.Content.Texture2DReader,")) return {};
    quint32 readerVersion = 0;
    in >> readerVersion;
    if (readIndex(in) != 0 || readIndex(in) != 1) return {};
    quint32 format = 0, width = 0, height = 0, levels = 0, length = 0;
    in >> format >> width >> height >> levels >> length;
    if (in.status() != QDataStream::Ok || format != 0 || !width || !height ||
        // The emote sheet is 1092 pixels tall; maxSize still bounds the pixel data.
        width > 2048 || height > 2048 || !levels || length != width * height * 4 ||
        length > data.size() - in.device()->pos()) return {};
    QImage image(reinterpret_cast<const uchar *>(data.constData() + in.device()->pos()),
                 int(width), int(height), QImage::Format_RGBA8888_Premultiplied);
    return image.copy();
}
