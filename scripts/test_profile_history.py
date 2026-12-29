import base64
import gzip
import json
import subprocess
import unittest
from profile_history import unpack

# Written by HistoryBlock.EncodeVerified of SkyProfiles with two versions
BLOCK = '0x1fa20000c4b039ef4ba42b9babc5d9776ec48e48a8c52f1ec88809c3c60d1c72c039b65d21500f9bd78183a9aa500064ffe7762f8060fd332a10c26fce41b95fa7e4e3501ed4c74cd81e8c28293c00efa373346c4483fa181600261c509696d9eeb448b2f8be20c35ecd87bd1a'


class ProfileHistoryTests(unittest.TestCase):
    def test_restores_the_rows_of_both_versions(self):
        rows = list(unpack({'profileid': 'profile', 'part': 'member', 'quarter': 20261, 'revision': 1, 'data': BLOCK}))
        self.assertEqual([('2026-01-03T03:04:05.678+00:00', '2026-01-03T03:09:05.678+00:00'),
                          ('2026-01-02T03:04:05.678+00:00', '2026-01-02T03:09:05.678+00:00')],
                         [(row['lastchange'], row['savedat']) for row in rows])
        for row, name in zip(rows, ['new', 'old']):
            data = json.loads(row['data'])
            self.assertEqual(('profile', 'member', '\u00a7a' + name), (row['profileid'], row['part'], data['name']))
            self.assertEqual(b'items of ' + name.encode(), gzip.decompress(base64.b64decode(data['inv'])))

    def test_refuses_unknown_formats_and_damaged_blocks(self):
        raw = subprocess.run(['brotli', '-dc'], input=bytes.fromhex(BLOCK[2:]), stdout=subprocess.PIPE, check=True).stdout
        for damaged in [b'\x02' + raw[1:], raw[:-1], raw + b'\0', raw[:1] + b'\xff\xff\xff\xff' + raw[5:]]:
            block = subprocess.run(['brotli', '-c'], input=damaged, stdout=subprocess.PIPE, check=True).stdout
            with self.assertRaises(ValueError):
                list(unpack({'profileid': 'profile', 'part': 'member', 'data': '0x' + block.hex()}))


if __name__ == '__main__':
    unittest.main()
