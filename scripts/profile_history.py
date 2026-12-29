"""Reads the compressed profile versions that SkyProfiles writes (Services/ProfileHistory.cs, HistoryBlock)."""
import base64
import datetime
import gzip
import io
import struct
import subprocess


def unpack(row):
    """Turns one history row into the rows its versions had in hypixel_skyblock_profiles."""
    # The brotli program, because the Python of cqlsh has no brotli module.
    raw = io.BytesIO(subprocess.run(['brotli', '-dc'], input=bytes.fromhex(row['data'][2:]), stdout=subprocess.PIPE, check=True).stdout)

    def take(length):
        piece = raw.read(length)
        if len(piece) != length:
            raise ValueError('Damaged history block')
        return piece

    def read(fields):
        return struct.unpack('<' + fields, take(struct.calcsize('<' + fields)))

    def text():
        zipped, length = read('?i')
        piece = take(length)
        return base64.b64encode(gzip.compress(piece)).decode() if zipped else piece.decode()

    block_format, versions = read('Bi')
    if block_format != 1:
        raise ValueError('Unknown history block format')
    for _ in range(versions):
        changed, saved, pieces = read('qqi')
        yield {'profileid': row['profileid'], 'part': row['part'], 'lastchange': timestamp(changed), 'savedat': timestamp(saved),
               'data': ''.join(text() for _ in range(pieces))}
    if raw.read():
        raise ValueError('Damaged history block')


def timestamp(milliseconds):
    return datetime.datetime.fromtimestamp(milliseconds / 1000, datetime.timezone.utc).isoformat(timespec='milliseconds')
