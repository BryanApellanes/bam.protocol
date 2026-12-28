"""Writes the actor-auth known-answer vectors in the parent directory.

Standard library only, and deterministic: signatures use RFC 6979 nonces, so a second run writes
the same bytes. The keys are derived from labels and are test keys, never to be used for anything
else. `csharp-produced.json` is not written here; see ../README.md.

The elliptic-curve arithmetic here is for writing test vectors only. It is not constant-time and
takes no care with its secrets. Do not copy it into a client or use it to sign anything real.

    python spec/vectors/tools/generate.py
"""
import base64
import datetime
import hashlib
import hmac
import json
import os
import re

P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
A = P - 3
N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
G = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
     0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)

# SubjectPublicKeyInfo prefixes for P-256; the public point follows each.
SPKI_NAMED = bytes.fromhex('3059301306072a8648ce3d020106082a8648ce3d030107034200')
SPKI_COMPRESSED = bytes.fromhex('3039301306072a8648ce3d020106082a8648ce3d030107032200')
# The explicit-parameter form, as `openssl ec -param_enc explicit` writes it (cofactor and seed included).
SPKI_EXPLICIT = base64.b64decode(
    'MIIBSzCCAQMGByqGSM49AgEwgfcCAQEwLAYHKoZIzj0BAQIhAP////8AAAABAAAA'
    'AAAAAAAAAAAA////////////////MFsEIP////8AAAABAAAAAAAAAAAAAAAA////'
    '///////////8BCBaxjXYqjqT57PrvVV2mIa8ZR0GsMxTsPY7zjw+J9JgSwMVAMSd'
    'NgiG5wSTamZ44ROdJreBn36QBEEEaxfR8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5'
    'RdiYwpZP40Li/hp/m47n60p8D54WK84zV2sxXs7LtkBoN79R9QIhAP////8AAAAA'
    '//////////+85vqtpxeehPO5ysL8YyVRAgEBA0IA')

OUT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..'))
PROFILE = os.path.normpath(os.path.join(OUT, '..', '..', 'bam.protocol', 'Profile'))


def csharp_string(file_name, pattern):
    """Reads one string literal from bam.protocol/Profile, so an OID's prefix and PEN have one source."""
    with open(os.path.join(PROFILE, file_name), encoding='utf-8-sig') as source:
        found = re.findall(pattern + r'\s*=\s*"([0-9.]+)"', source.read())
    assert len(found) == 1, (file_name, pattern, found)
    return found[0]


def three_headz_oid(*arcs):
    """An OID under the Three Headz PEN, built as OidProvider.GetIdentifier builds it (spec/oids.md)."""
    prefix = csharp_string('OIDProvider.cs', r'IANA_ASSIGNED_PATH')
    pen = csharp_string('ThreeHeadzPen.cs', r'Decimal')
    return '.'.join([prefix, pen] + [str(arc) for arc in arcs])


CERTIFICATE_EXTENSIONS_ARC, CHAIN_REF_ARC = 1, 1


def add(p1, p2):
    if p1 is None:
        return p2
    if p2 is None:
        return p1
    x1, y1 = p1
    x2, y2 = p2
    if x1 == x2 and (y1 + y2) % P == 0:
        return None
    if p1 == p2:
        slope = (3 * x1 * x1 + A) * pow(2 * y1, -1, P) % P
    else:
        slope = (y2 - y1) * pow(x2 - x1, -1, P) % P
    x3 = (slope * slope - x1 - x2) % P
    return x3, (slope * (x1 - x3) - y1) % P


def multiply(k, point):
    result = None
    while k:
        if k & 1:
            result = add(result, point)
        point = add(point, point)
        k >>= 1
    return result


def b32(value):
    return value.to_bytes(32, 'big')


def rfc6979(d, digest):
    h1 = b32(int.from_bytes(digest, 'big') % N)
    x = b32(d)
    v = b'\x01' * 32
    k = b'\x00' * 32
    k = hmac.new(k, v + b'\x00' + x + h1, hashlib.sha256).digest()
    v = hmac.new(k, v, hashlib.sha256).digest()
    k = hmac.new(k, v + b'\x01' + x + h1, hashlib.sha256).digest()
    v = hmac.new(k, v, hashlib.sha256).digest()
    while True:
        v = hmac.new(k, v, hashlib.sha256).digest()
        candidate = int.from_bytes(v, 'big')
        if 1 <= candidate < N:
            return candidate
        k = hmac.new(k, v + b'\x00', hashlib.sha256).digest()
        v = hmac.new(k, v, hashlib.sha256).digest()


def sign(d, message):
    """ECDSA over SHA-256 of message; returns (r, s)."""
    digest = hashlib.sha256(message).digest()
    z = int.from_bytes(digest, 'big')
    k = rfc6979(d, digest)
    r = multiply(k, G)[0] % N
    s = pow(k, -1, N) * (z + r * d) % N
    assert r and s
    return r, s


def der_integer(value):
    raw = value.to_bytes((value.bit_length() + 7) // 8 or 1, 'big')
    if raw[0] & 0x80:
        raw = b'\x00' + raw
    return b'\x02' + bytes([len(raw)]) + raw


def der(r, s):
    body = der_integer(r) + der_integer(s)
    assert len(body) < 128
    return b'\x30' + bytes([len(body)]) + body


def raw(r, s):
    return b32(r) + b32(s)


def b64(data):
    return base64.b64encode(data).decode('ascii')


def b64url(data):
    return base64.urlsafe_b64encode(data).decode('ascii').rstrip('=')


class Key:
    def __init__(self, name, note):
        self.name = name
        self.note = note
        self.d = int.from_bytes(hashlib.sha256(('bam-wire test key: ' + name).encode()).digest(), 'big') % (N - 1) + 1
        self.x, self.y = multiply(self.d, G)
        self.point = b'\x04' + b32(self.x) + b32(self.y)
        self.spki = SPKI_NAMED + self.point

    def fingerprint(self):
        return hashlib.sha256(self.spki).hexdigest()

    def describe(self):
        return {
            'name': self.name,
            'note': self.note,
            'privateScalarHex': b32(self.d).hex(),
            'publicPointHex': self.point.hex(),
            'spkiNamedCurveBase64': b64(self.spki),
            'spkiExplicitParametersBase64': b64(SPKI_EXPLICIT + self.point),
            'spkiCompressedPointBase64': b64(SPKI_COMPRESSED + bytes([2 + (self.y & 1)]) + b32(self.x)),
            'fingerprint': self.fingerprint(),
        }


ACTOR = Key('actor', 'The enrolled actor. Signs client tokens and request proofs.')
SERVER = Key('server', 'The host. Signs server tokens.')
OTHER = Key('other', 'A key that is not registered. Its signatures must be refused.')
KEYS = {key.name: key for key in (ACTOR, SERVER, OTHER)}


def write(name, document):
    path = os.path.join(OUT, name)
    with open(path, 'w', encoding='utf-8', newline='\n') as handle:
        json.dump(document, handle, indent=2, ensure_ascii=True)
        handle.write('\n')
    print('wrote', name)


def keys():
    fixture_point = base64.b64decode(
        'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE3z51Z1uB07fK6X10tqf6L1DiwyjP'
        'rwTKEK9qFwc3nP19jhVyDCzid58trbYgiI25hKv1zMkw1STmzULy0s7tGg==')[len(SPKI_NAMED):]
    x = int.from_bytes(fixture_point[1:33], 'big')
    y = int.from_bytes(fixture_point[33:], 'big')
    write('keys.json', {
        'description': 'P-256 test keys. Each private scalar is SHA-256("bam-wire test key: <name>") reduced into [1, n-1]. '
                       'The fingerprint is the lowercase hex SHA-256 of the named-curve SubjectPublicKeyInfo with an '
                       'uncompressed point; every encoding of one key has that one fingerprint.',
        'keys': [key.describe() for key in KEYS.values()],
        'publicOnly': [{
            'name': 'openssl-fixture',
            'note': 'A key made by openssl, with no private half here. Its fingerprint is what '
                    '`openssl ec -pubin -param_enc named_curve -conv_form uncompressed -outform DER | sha256sum` prints.',
            'publicPointHex': fixture_point.hex(),
            'spkiNamedCurveBase64': b64(SPKI_NAMED + fixture_point),
            'spkiExplicitParametersBase64': b64(SPKI_EXPLICIT + fixture_point),
            'spkiCompressedPointBase64': b64(SPKI_COMPRESSED + bytes([2 + (y & 1)]) + b32(x)),
            'fingerprint': hashlib.sha256(SPKI_NAMED + fixture_point).hexdigest(),
        }],
    })


def split(target):
    question = target.find('?')
    path = target if question < 0 else target[:question]
    query = '' if question < 0 else target[question:]
    return path or '/', query


def compose(method, target, timestamp, nonce, body):
    path, query = split(target)
    return '\n'.join(['BAM-REQUEST-PROOF-1', method.upper(), path, query, str(timestamp), nonce,
                      hashlib.sha256(body).hexdigest()])


def compose2(audience, method, target, timestamp, nonce, body):
    # Version 2 (bam.protocol#112): the version line, the receiving host's canonical origin, then version 1's
    # other six lines unchanged.
    version1 = compose(method, target, timestamp, nonce, body)
    return '\n'.join(['BAM-REQUEST-PROOF-2', audience]) + version1[len('BAM-REQUEST-PROOF-1'):]


CANONICAL_CASES = [
    ('the documented example', 'post', '/a?b=1', 1760529600, '0123456789abcdef', b''),
    ('no query', 'GET', '/', 1790000000, 'AAAAAAAAAAAAAAAA', b''),
    ('a JSON body', 'POST', '/invoke', 1790000000, 'nonce-with_dash-0001',
     b'{"OperationIdentifier":"Sample.Greeter+Greet, Sample","Arguments":{"name":"Ada"}}'),
    ('percent-encoding is signed as sent', 'PUT', '/a%20b/caf%C3%A9?x=%2F&y=a+b', 1790000000, '00000000000000000000000000000000', b'x'),
    ('an empty query keeps its question mark', 'DELETE', '/a?', 1790000000, 'abcdefghijklmnop', b''),
    ('only the first question mark splits', 'GET', '/a?b=1?c=2', 1790000000, 'abcdefghijklmnop', b''),
    ('dot segments are not resolved', 'GET', '/a/../b//c', 1790000000, 'abcdefghijklmnop', b''),
    ('binary body', 'POST', '/upload', 1790000000, 'abcdefghijklmnop', bytes(range(256))),
    ('the longest nonce', 'POST', '/a', 1, 'z' * 128, b'body'),
]


def canonical_request():
    cases = []
    for name, method, target, timestamp, nonce, body in CANONICAL_CASES:
        path, query = split(target)
        text = compose(method, target, timestamp, nonce, body)
        cases.append({
            'name': name, 'method': method, 'target': target, 'timestamp': timestamp, 'nonce': nonce,
            'bodyHex': body.hex(), 'path': path, 'query': query,
            'bodySha256Hex': hashlib.sha256(body).hexdigest(),
            'canonical': text, 'canonicalUtf8Hex': text.encode('utf-8').hex(),
        })
    write('canonical-request.json', {
        'description': 'The text a request proof signs: seven fields joined by a line feed, with no trailing line feed. '
                       'The target is the request target exactly as sent on the request line.',
        'cases': cases,
        'refusedTargets': [
            {'name': 'empty', 'target': ''},
            {'name': 'absolute form', 'target': 'http://host/a'},
            {'name': 'no leading slash', 'target': 'a/b'},
            {'name': 'asterisk form', 'target': '*'},
            {'name': 'a fragment', 'target': '/a#top'},
            {'name': 'a fragment after the query', 'target': '/a?b=1#top'},
        ],
        'wellFormedNonces': ['0123456789abcdef', 'ABCDEFGHIJKLMNOP', 'a-b_c-d_e-f_g-h_', 'z' * 128],
        'malformedNonces': [
            {'name': 'empty', 'nonce': ''},
            {'name': 'fifteen characters', 'nonce': '0123456789abcde'},
            {'name': 'one hundred and twenty-nine characters', 'nonce': 'z' * 129},
            {'name': 'a plus sign', 'nonce': '0123456789abcde+'},
            {'name': 'a slash', 'nonce': '0123456789abcde/'},
            {'name': 'padding', 'nonce': '0123456789abcde='},
            {'name': 'a space', 'nonce': '0123456789 abcdef'},
            {'name': 'a non-ASCII letter', 'nonce': '0123456789abcdéf'},
        ],
    })


def signatures():
    text = compose('POST', '/invoke', 1790000000, 'nonce-with_dash-0001', b'{"a":1}')
    r, s = sign(ACTOR.d, text.encode())
    other_r, other_s = sign(OTHER.d, text.encode())
    plain_r, plain_s = sign(ACTOR.d, b'hello')

    def case(name, key, signed, signature, algorithm, verifies):
        return {'name': name, 'key': key, 'text': signed, 'algorithm': algorithm,
                'signatureBase64': b64(signature), 'verifies': verifies}

    write('signatures.json', {
        'description': 'ECDSA P-256 signatures over the UTF-8 bytes of the text, hashed with SHA-256. A signature is the '
                       'ASN.1 DER SEQUENCE of r and s, in standard base64. The raw 64-byte r||s form is refused. '
                       'A null algorithm means the header was not sent.',
        'cases': [
            case('a request proof', 'actor', text, der(r, s), 'SHA256WITHECDSA', True),
            case('no algorithm named', 'actor', text, der(r, s), None, True),
            case('the algorithm name in lower case', 'actor', text, der(r, s), 'sha256withecdsa', True),
            case('plain text', 'actor', 'hello', der(plain_r, plain_s), 'SHA256WITHECDSA', True),
            case('one character of the text changed', 'actor', text + ' ', der(r, s), 'SHA256WITHECDSA', False),
            case('signed by another key', 'actor', text, der(other_r, other_s), 'SHA256WITHECDSA', False),
            case('the raw r||s form', 'actor', text, raw(r, s), 'SHA256WITHECDSA', False),
            case('one bit of s changed', 'actor', text, der(r, s ^ 1), 'SHA256WITHECDSA', False),
            case('an algorithm outside the allow-list', 'actor', text, der(r, s), 'SHA1WITHECDSA', False),
            case('no hash', 'actor', text, der(r, s), 'NONEwithECDSA', False),
            case('an empty signature', 'actor', text, b'', 'SHA256WITHECDSA', False),
        ],
    })


def der_raw():
    def pair(name, r, s):
        return {'name': name, 'rHex': b32(r).hex(), 'sHex': b32(s).hex(), 'derHex': der(r, s).hex(), 'rawHex': raw(r, s).hex()}

    r, s = sign(ACTOR.d, b'hello')
    write('der-raw.json', {
        'description': 'One signature in its two encodings. The wire carries DER; WebCrypto and JOSE libraries produce and '
                       'expect raw r||s (each 32 bytes, big-endian, zero-padded), so a client converts both ways. A DER '
                       'INTEGER is minimal: no leading zero bytes, except one when the high bit is set.',
        'cases': [
            pair('a real signature', r, s),
            pair('both high bits set', 1 << 255, (1 << 255) + 1),
            pair('both high bits clear', (1 << 254) + 5, (1 << 254) + 7),
            pair('r is one byte', 1, (1 << 255) + 3),
            pair('s is thirty-one bytes', (1 << 255) + 9, (1 << 247) + 1),
            pair('r has a zero byte inside', 0x7F00FF << 200, 0x100 << 240),
        ],
    })


def system_text_json(value):
    """A JSON string as System.Text.Json writes it by default, for the characters used here."""
    return json.dumps(value).replace('+', '\\u002B')


def token_parts(claims):
    header = '{"alg":"ES256","typ":"JWT"}'
    payload = '{' + ','.join(
        system_text_json(name) + ':' + (str(value) if isinstance(value, int) else system_text_json(value))
        for name, value in claims.items()) + '}'
    return header, payload, b64url(header.encode()) + '.' + b64url(payload.encode())


def unreadable(claims):
    """A token whose signature is good and whose claims the host cannot read."""
    payload = json.dumps(claims, separators=(',', ':'))
    signing_input = b64url(b'{"alg":"ES256","typ":"JWT"}') + '.' + b64url(payload.encode())
    r, s = sign(ACTOR.d, signing_input.encode())
    return signing_input + '.' + b64url(der(r, s))


def tokens():
    fingerprint = ACTOR.fingerprint()
    sets = [
        ('a client token', 'actor', {'sub': 'ada', 'sid': '0123456789abcdef0123456789abcdef', 'iss': 'client',
                                     'iat': 1790000000, 'exp': 1790000120, 'aud': 'https://api.example.test'}),
        ('a client token without an audience', 'actor', {'sub': 'ada', 'sid': 'fedcba9876543210fedcba9876543210',
                                                         'iss': 'client', 'iat': 1790000000, 'exp': 1790000300}),
        ('a server token', 'server', {'sub': 'ada', 'sid': '00112233445566778899aabbccddeeff', 'iss': 'bam',
                                      'iat': 1790000000, 'exp': 1790002700, 'kfp': fingerprint}),
        ('a handle with a plus sign', 'actor', {'sub': 'ada+test@example.test', 'sid': '0123456789abcdef0123456789abcdef',
                                                'iss': 'client', 'iat': 1790000000, 'exp': 1790000120}),
    ]
    cases = []
    for name, key, claims in sets:
        header, payload, signing_input = token_parts(claims)
        r, s = sign(KEYS[key].d, signing_input.encode())
        cases.append({
            'name': name, 'key': key, 'claims': claims, 'headerJson': header, 'payloadJson': payload,
            'signingInput': signing_input, 'signatureDerHex': der(r, s).hex(),
            'token': signing_input + '.' + b64url(der(r, s)),
        })
    header, payload, signing_input = token_parts(sets[0][2])
    r, s = sign(ACTOR.d, signing_input.encode())
    other_r, other_s = sign(OTHER.d, signing_input.encode())
    tampered = token_parts(dict(sets[0][2], sub='eve'))[2]
    write('tokens.json', {
        'description': 'Tokens are three base64url segments without padding: header, payload, signature. The signature is '
                       'ECDSA P-256 with SHA-256 over the ASCII bytes of "header.payload", as ASN.1 DER. The header says '
                       'ES256, but a JOSE ES256 signature is raw r||s and is refused. headerJson and payloadJson are the '
                       'bytes the C# implementation writes for these claims; a verifier accepts any JSON layout. '
                       'The unreadable tokens are signed by the actor key and still refused: a required claim is '
                       'missing, or iat or exp is not a JSON integer.',
        'cases': cases,
        'refused': [
            {'name': 'signed by another key', 'key': 'actor', 'token': signing_input + '.' + b64url(der(other_r, other_s))},
            {'name': 'a JOSE raw signature', 'key': 'actor', 'token': signing_input + '.' + b64url(raw(r, s))},
            {'name': 'the payload changed after signing', 'key': 'actor', 'token': tampered + '.' + b64url(der(r, s))},
            {'name': 'two segments', 'key': 'actor', 'token': signing_input},
            {'name': 'an empty signature', 'key': 'actor', 'token': signing_input + '.'},
        ],
        'unreadable': [
            {'name': 'iat with a fraction', 'token': unreadable(dict(sets[0][2], iat=1790000000.5))},
            {'name': 'exp as a string', 'token': unreadable(dict(sets[0][2], exp='1790000120'))},
            {'name': 'no sid', 'token': unreadable({k: v for k, v in sets[0][2].items() if k != 'sid'})},
            {'name': 'no sub', 'token': unreadable({k: v for k, v in sets[0][2].items() if k != 'sub'})},
            {'name': 'no iss', 'token': unreadable({k: v for k, v in sets[0][2].items() if k != 'iss'})},
        ],
    })


def request_proofs():
    now = 1790000000
    body = b'{"OperationIdentifier":"Sample.Greeter+Greet, Sample","Arguments":{"name":"Ada"}}'

    def proof(name, verified, method='POST', target='/invoke?trace=1', sent_body=body, timestamp=now,
              nonce='proof-nonce-0001', key=ACTOR, signed=None, headers=None, why=None):
        text = compose(*(signed or (method, target, timestamp, nonce, sent_body)))
        r, s = sign(key.d, text.encode())
        sent = {
            'X-Bam-Body-Signature': b64(der(r, s)),
            'X-Bam-Body-Signature-Algorithm': 'SHA256WITHECDSA',
            'X-Bam-Timestamp': str(timestamp),
            'X-Bam-Proof-Nonce': nonce,
        }
        for header, value in (headers or {}).items():
            if value is None:
                del sent[header]
            else:
                sent[header] = value
        entry = {'name': name, 'method': method, 'target': target, 'bodyHex': sent_body.hex(), 'headers': sent, 'verified': verified}
        if why:
            entry['why'] = why
        return entry

    write('request-proof.json', {
        'description': 'Whole requests as a host with default settings judges them. The caller is the actor key, the clock '
                       'reads nowUnixSeconds, and a proof may be maxAgeSeconds old or ahead. Each case is judged by a host '
                       'that has seen no nonce before, except replays, which are judged twice.',
        'nowUnixSeconds': now,
        'maxAgeSeconds': 300,
        'signingKey': 'actor',
        'cases': [
            proof('a signed POST', True),
            proof('a GET with no body', True, method='GET', target='/things', sent_body=b''),
            proof('no algorithm header', True, headers={'X-Bam-Body-Signature-Algorithm': None}),
            proof('exactly as old as allowed', True, timestamp=now - 300),
            proof('exactly as far ahead as allowed', True, timestamp=now + 300),
            proof('one second too old', False, timestamp=now - 301, why='timestamp outside the window'),
            proof('one second too far ahead', False, timestamp=now + 301, why='timestamp outside the window'),
            proof('the body changed after signing', False, sent_body=body + b' ',
                  signed=('POST', '/invoke?trace=1', now, 'proof-nonce-0001', body), why='the body digest differs'),
            proof('the query changed after signing', False, target='/invoke?trace=2',
                  signed=('POST', '/invoke?trace=1', now, 'proof-nonce-0001', body), why='the query is signed'),
            proof('the method changed after signing', False, method='PUT',
                  signed=('POST', '/invoke?trace=1', now, 'proof-nonce-0001', body), why='the method is signed'),
            proof('signed by a key that is not the caller\'s', False, key=OTHER, why='wrong key'),
            proof('no signature header', False, headers={'X-Bam-Body-Signature': None}, why='missing header'),
            proof('no timestamp header', False, headers={'X-Bam-Timestamp': None}, why='missing header'),
            proof('no nonce header', False, headers={'X-Bam-Proof-Nonce': None}, why='missing header'),
            proof('a timestamp with a sign', False, headers={'X-Bam-Timestamp': '+' + str(now)}, why='digits only'),
            proof('a timestamp in milliseconds', False, timestamp=now * 1000, why='timestamp outside the window'),
            proof('a short nonce', False, nonce='short', signed=('POST', '/invoke?trace=1', now, 'proof-nonce-0001', body),
                  why='malformed nonce'),
            proof('an algorithm outside the allow-list', False, headers={'X-Bam-Body-Signature-Algorithm': 'SHA1WITHECDSA'},
                  why='algorithm not allowed'),
            proof('a fragment in the target', False, target='/invoke#top', why='not an origin-form target'),
        ],
        'replays': [
            proof('the same proof sent twice', True, nonce='proof-nonce-replay'),
        ],
    })


def messages():
    import datetime
    expires = 1790002700
    instant = datetime.datetime.fromtimestamp(expires, datetime.timezone.utc).isoformat()
    fraction = instant.replace('+00:00', '.1234567+00:00')
    pem = 'PEM text of the public key'
    write('messages.json', {
        'description': 'JSON bodies as a host with default settings reads and writes them. Request property names are '
                       'matched without regard to case; every listed property must be present. A request marked '
                       'not accepted is answered 400 before any handler runs, with no body outside the Development environment. Responses are written '
                       'in camelCase by default, and a host can change that, so a client reads names without regard '
                       'to case. expiresUtc carries from zero to seven fractional digits; a real host writes seven.',
        'requests': [
            {'name': 'register', 'kind': 'register', 'accepted': True,
             'json': json.dumps({'KeySetHandle': 'ada', 'PublicRsaKeyPem': '', 'PublicEccKeyPem': pem})},
            {'name': 'register in camelCase', 'kind': 'register', 'accepted': True,
             'json': json.dumps({'keySetHandle': 'ada', 'publicRsaKeyPem': '', 'publicEccKeyPem': pem})},
            {'name': 'register without the RSA property', 'kind': 'register', 'accepted': False,
             'json': json.dumps({'KeySetHandle': 'ada', 'PublicEccKeyPem': pem})},
            {'name': 'token', 'kind': 'token', 'accepted': True, 'json': json.dumps({'ClientToken': 'a.b.c'})},
            {'name': 'token without its property', 'kind': 'token', 'accepted': False, 'json': '{}'},
        ],
        'responses': [
            {'name': 'registered', 'kind': 'register', 'keySetHandle': 'ada', 'json': '{"keySetHandle":"ada"}'},
            {'name': 'token issued on a whole second', 'kind': 'token', 'token': 'a.b.c', 'expiresUtc': instant,
             'keyFingerprint': ACTOR.fingerprint(),
             'json': '{"token":"a.b.c","expiresUtc":"%s","keyFingerprint":"%s"}' % (instant, ACTOR.fingerprint())},
            {'name': 'token issued, as a real host writes the time', 'kind': 'token', 'token': 'a.b.c', 'expiresUtc': fraction,
             'keyFingerprint': ACTOR.fingerprint(),
             'json': '{"token":"a.b.c","expiresUtc":"%s","keyFingerprint":"%s"}' % (fraction, ACTOR.fingerprint())},
            {'name': 'refused', 'kind': 'failure', 'message': 'Authentication failed.',
             'json': '{"messages":["Authentication failed."]}'},
        ],
    })

AUDIENCES = [
    ('already canonical', 'https://www.bamapps.net'),
    ('upper-case scheme and host', 'HTTPS://WWW.BamApps.NET'),
    ('a trailing slash', 'https://www.bamapps.net/'),
    ('the default https port', 'https://www.bamapps.net:443'),
    ('the default http port', 'http://localhost:80/'),
    ('a port that is not the default', 'https://localhost:8443'),
    ('http on the https port keeps it', 'http://localhost:443'),
    ('an internationalised host, written in its xn-- form', 'https://XN--BCHER-KVA.example'),
    ('an IPv4 address', 'http://127.0.0.1:8080'),
    ('an IPv6 address, in brackets', 'http://[::1]:8080'),
    ('an IPv6 address on the default port', 'https://[::1]:443/'),
]

REFUSED_AUDIENCES = [
    ('empty', ''),
    ('no scheme', 'www.bamapps.net'),
    ('another scheme', 'ftp://www.bamapps.net'),
    ('a path', 'https://www.bamapps.net/app'),
    ('a double slash', 'https://www.bamapps.net//'),
    ('an empty query', 'https://www.bamapps.net/?'),
    ('a query', 'https://www.bamapps.net?x=1'),
    ('an empty fragment', 'https://www.bamapps.net/#'),
    ('user information', 'https://user@www.bamapps.net'),
    ('leading whitespace', ' https://www.bamapps.net'),
    ('a trailing line feed', 'https://www.bamapps.net\n'),
    ('a trailing dot on the host', 'https://www.bamapps.net.'),
    ('an internationalised host in Unicode', 'https://b\u00fccher.example'),
    ('a deviation character, where IDNA 2003 and 2008 differ', 'https://stra\u00dfe.example'),
    ('empty user information', 'https://@www.bamapps.net'),
    ('a port with a leading zero', 'https://www.bamapps.net:0443'),
    ('a colon with no port', 'https://www.bamapps.net:'),
    ('a short IPv4 spelling', 'http://127.1'),
    ('a hexadecimal IPv4 spelling', 'http://0x7f.0.0.1'),
    ('an IPv4 address with leading zeros', 'http://127.000.000.001'),
    ('an uncompressed IPv6 address', 'http://[0:0:0:0:0:0:0:1]:8080'),
    ('an IPv6 zone id', 'http://[fe80::1%25eth0]'),
]


def canonical_origin(value):
    # An independent reading of the spec's rules, so the C# implementation is checked against something it didn't
    # write. It covers the accepted forms in AUDIENCES only: ASCII text (an internationalised host already in its xn--
    # form, so no IDNA codec is involved), a registered name, IPv4, or a compressed IPv6 address in brackets.
    assert value.isascii()
    scheme, rest = value.split('://', 1)
    scheme = scheme.lower()
    authority = rest[:-1] if rest.endswith('/') else rest
    assert '/' not in authority and '?' not in authority and '#' not in authority and '@' not in authority
    if authority.startswith('['):
        host, _, after = authority.partition(']')
        host += ']'
        port = after[1:] if after.startswith(':') else ''
    else:
        host, _, port = authority.partition(':')
    assert port == '' or (port.isdigit() and not port.startswith('0'))
    default = {'http': '80', 'https': '443'}[scheme]
    return scheme + '://' + host.lower() + ('' if port in ('', default) else ':' + port)


def request_proofs_v2():
    now = 1790000000
    audience = 'https://www.bamapps.net'
    other = 'https://www.whoiam.is'
    body = b'{"OperationIdentifier":"Sample.Greeter+Greet, Sample","Arguments":{"name":"Ada"}}'
    method, target, nonce = 'POST', '/invoke?trace=1', 'proof-nonce-0002'

    def proof(name, verified, signed_for=audience, version='2', why=None):
        if signed_for is None:
            text = compose(method, target, now, nonce, body)
        else:
            text = compose2(signed_for, method, target, now, nonce, body)
        r, s_ = sign(ACTOR.d, text.encode())
        sent = {
            'X-Bam-Body-Signature': b64(der(r, s_)),
            'X-Bam-Body-Signature-Algorithm': 'SHA256WITHECDSA',
            'X-Bam-Timestamp': str(now),
            'X-Bam-Proof-Nonce': nonce,
        }
        if version is not None:
            sent['X-Bam-Proof-Version'] = version
        entry = {'name': name, 'method': method, 'target': target, 'bodyHex': body.hex(), 'headers': sent,
                 'signedText': text, 'verified': verified}
        if why:
            entry['why'] = why
        return entry

    write('request-proof-v2.json', {
        'description': 'Version 2 request proofs (bam.protocol#112), which sign the receiving host\'s canonical origin on '
                       'the line after the version line. Each case is judged by a host in the middle of the rollover: it '
                       'accepts versions 1 and 2, its audience is hostAudience, the caller is the actor key, the clock '
                       'reads nowUnixSeconds, and it has seen no nonce before. X-Bam-Proof-Version absent means 1.',
        'nowUnixSeconds': now,
        'maxAgeSeconds': 300,
        'signingKey': 'actor',
        'hostAudience': audience,
        'acceptedVersions': [1, 2],
        'audiences': [{'name': name, 'input': value, 'canonical': canonical_origin(value)} for name, value in AUDIENCES],
        'refusedAudiences': [{'name': name, 'input': value} for name, value in REFUSED_AUDIENCES],
        'cases': [
            proof('a version 2 proof for this host', True),
            proof('a version 1 proof while version 1 is still accepted', True, signed_for=None, version=None),
            proof('a version 2 proof made for another host', False, signed_for=other,
                  why='the audience line is signed; a proof for ' + other + ' fails at ' + audience),
            proof('a version 2 proof with its version header removed', False, version=None,
                  why='checked as version 1, whose text differs from what was signed'),
            proof('a version 2 proof relabelled as version 1', False, version='1',
                  why='checked as version 1, whose text differs from what was signed'),
            proof('a version 1 proof relabelled as version 2', False, signed_for=None, version='2',
                  why='checked as version 2, whose text differs from what was signed'),
            proof('an unknown version', False, version='3', why='only 1 and 2 exist'),
            proof('a version written with a leading zero', False, version='02', why='versions are written as one digit'),
        ],
    })


# ---------------------------------------------------------------------------------------------------------------
# Account key chain (bam.protocol#103, spec/account-key-chain.md)

ACCOUNT_TAG = 'BAM-ACCOUNT-KEY-1'
ENVELOPE_MAGIC = b'BAMAKE1'


JOIN_TAG = 'BAM-ACCOUNT-JOIN-1'
CONSENT_OPS = ('genesis', 'add-device', 'reset-devices')
# Every account key chain test key, by its SPKI in base64url, so an entry's consent can be signed by the keys it lists.
ACCOUNT_KEYS = {}


def account_key(name):
    key = Key(name, 'Account key chain test key.')
    ACCOUNT_KEYS[b64url(key.spki)] = key
    return key


def join_payload(level, chain_id, device_b64, request_b64, protection, nonce):
    """The BAM-ACCOUNT-JOIN-1 payload both listed keys sign (bam.protocol#374): level, chain, device, request, protection
    and nonce, one key:value line each after the tag, joined by a line feed with none at the end."""
    lines = ['level:' + level, 'chain:' + chain_id, 'device:' + device_b64, 'request:' + request_b64,
             'protection:' + protection, 'nonce:' + nonce]
    return (JOIN_TAG + '\n' + '\n'.join(lines)).encode('utf-8')


def consent_fields(level, chain_id, device_b64, request_b64, protection, nonce=None, device_key=None, request_key=None):
    """The consent's three lines, signed by the keys listed (or by the keys given, to sign for something else)."""
    nonce = nonce or b64url(hashlib.sha256(('account consent nonce ' + chain_id + ' ' + device_b64).encode()).digest()[:16])
    payload = join_payload(level, chain_id, device_b64, request_b64, protection, nonce)
    device_key = device_key or ACCOUNT_KEYS[device_b64]
    request_key = request_key or ACCOUNT_KEYS[request_b64]
    return [('nonce', nonce), ('devicesig', b64url(der(*low_s_sign(device_key.d, payload)))),
            ('requestsig', b64url(der(*low_s_sign(request_key.d, payload))))]


def with_consent(op, fields, chain_id, level='dev'):
    """An entry's fields with its listed keys' consent appended, for an op that lists a device and carries no consent
    lines yet; any other fields as they are. Genesis's own level wins over `level`."""
    if op not in CONSENT_OPS or any(key == 'nonce' for key, _ in fields):
        return list(fields)
    values = dict(fields)
    return list(fields) + consent_fields(values.get('level', level), chain_id, values['device'], values['request'], values['protection'])


def account_payload(lines):
    return (ACCOUNT_TAG + '\n' + '\n'.join(lines)).encode('utf-8')


def envelope_der(payload, signature):
    return ENVELOPE_MAGIC + b'\x01' + b''.join(len(part).to_bytes(4, 'big') + part for part in (payload, signature))


def envelope_webauthn(payload, authenticator_data, client_data_json, signature, rp_id, salt):
    parts = (payload, authenticator_data, client_data_json, signature, rp_id.encode('ascii'), salt)
    return ENVELOPE_MAGIC + b'\x02' + b''.join(len(part).to_bytes(4, 'big') + part for part in parts)


def cose_ec2(key):
    # {1: 2 (EC2), 3: -7 (ES256), -1: 1 (P-256), -2: x, -3: y}, canonical CBOR.
    return bytes.fromhex('a50102032620012158 20'.replace(' ', '')) + b32(key.x) + bytes.fromhex('225820') + b32(key.y)


def tag(salt_label, value):
    salt = hashlib.sha256(salt_label.encode()).digest()[:16]
    return hmac.new(salt, value.encode(), hashlib.sha256).hexdigest()


def low_s_sign(d, message):
    """sign(), with s replaced by n - s when s is above n/2: the one form an account key chain envelope carries."""
    r, s = sign(d, message)
    return r, min(s, N - s)


def account_key_chain():
    device_a, request_a = account_key('account device a'), account_key('account request a')
    device_b, request_b = account_key('account device b'), account_key('account request b')
    device_s, request_s = account_key('account device s'), account_key('account request s')
    device_x, request_x = account_key('account device x'), account_key('account request x')
    recovery = account_key('account recovery passkey')
    account = device_a.fingerprint()
    credential = hashlib.sha256(b'account recovery credential').digest()[:16]
    rp_tag = tag('account salt rp', 'whoiam.is')
    domain_1, handle_1 = tag('account salt domain 1', 'whoiam.is'), tag('account salt handle 1', 'ada')
    domain_2, handle_2 = tag('account salt domain 2', 'bamapps.net'), tag('account salt handle 2', 'ada')
    nonce_1 = b64url(hashlib.sha256(b'account link nonce 1').digest()[:18])
    nonce_2 = b64url(hashlib.sha256(b'account link nonce 2').digest()[:18])
    since_a, since_s = 1764460800, 1764547200

    def device_fields(device, request, name, protection):
        return [('device', b64url(device.spki)), ('request', b64url(request.spki)), ('name', name), ('protection', protection)]

    def entry(seq, prev, op, fields, signer, of_account=None):
        fields = with_consent(op, fields, of_account or account)
        lines = ['account:' + (of_account or account), 'seq:' + str(seq), 'prev:' + prev, 'op:' + op]
        lines += [key + ':' + value for key, value in fields]
        lines.append('signer:' + signer.fingerprint())
        payload = account_payload(lines)
        r, s_ = low_s_sign(signer.d, payload)
        envelope = envelope_der(payload, der(r, s_))
        return {'seq': seq, 'op': op, 'signer': signer.fingerprint(), 'fields': dict(fields), 'payload': payload,
                'envelope': envelope, 'hash': hashlib.sha256(envelope).hexdigest()}

    level = 'dev'
    steps = [
        ('genesis', device_fields(device_a, request_a, 'Laptop', 'hardware') + [('level', level)], device_a),
        ('add-device', device_fields(device_b, request_b, 'Phone', 'strongbox'), device_a),
        ('add-recovery', [('rptag', rp_tag), ('credential', b64url(credential)), ('cosekey', b64url(cose_ec2(recovery)))], device_b),
        ('link', [('domaintag', domain_1), ('handletag', handle_1), ('nonce', nonce_1)], device_a),
        ('add-device', device_fields(device_s, request_s, 'Browser', 'software'), device_b),
        ('link', [('domaintag', domain_2), ('handletag', handle_2), ('nonce', nonce_2)], device_s),
        ('unlink', [('domaintag', domain_1)], device_a),
        ('remove-device', [('fingerprint', device_a.fingerprint()), ('reason', 'retired'), ('since', '')], device_b),
        ('mark-compromised', [('fingerprint', device_a.fingerprint()), ('since', str(since_a))], device_b),
        ('remove-device', [('fingerprint', device_s.fingerprint()), ('reason', 'compromised'), ('since', str(since_s))], device_b),
    ]
    chain = []
    prev = ''
    for seq, (op, fields, signer) in enumerate(steps):
        made = entry(seq, prev, op, fields, signer)
        chain.append(made)
        prev = made['hash']

    def after(count, op, fields, signer, prev_override=None, seq_override=None):
        """The first `count` entries of the chain, then one more."""
        seq = count if seq_override is None else seq_override
        last = chain[count - 1]['hash'] if prev_override is None else prev_override
        return [e['envelope'] for e in chain[:count]] + [entry(seq, last, op, fields, signer)['envelope']]

    swapped = chain[1]['payload']
    r, s_ = low_s_sign(device_b.d, swapped)
    twin_r, twin_s = low_s_sign(device_a.d, chain[1]['payload'])
    high_s_twin = envelope_der(chain[1]['payload'], der(twin_r, N - twin_s))
    # One more leading zero than the minimal encoding needs, whether or not the minimal one already has one.
    minimal_r = der_integer(twin_r)[2:]
    padded_r = b'\x02' + bytes([len(minimal_r) + 1]) + b'\x00' + minimal_r
    s_part = der(twin_r, twin_s)[2 + len(der_integer(twin_r)):]
    non_minimal = envelope_der(chain[1]['payload'], bytes([0x30, len(padded_r) + len(s_part)]) + padded_r + s_part)

    # The consent (bam.protocol#374): device b's add-device at seq 1, with a consent missing, half signed or signed by
    # device b's two keys for something other than what the entry lists.
    phone_fields = device_fields(device_b, request_b, 'Phone', 'strongbox')
    phone_spki, phone_request_spki = b64url(device_b.spki), b64url(request_b.spki)
    good_consent = dict(consent_fields(level, account, phone_spki, phone_request_spki, 'strongbox'))
    no_consent = [('nonce', ''), ('devicesig', ''), ('requestsig', '')]

    def signed_for(lvl=level, chain_id=account, device_b64=phone_spki, request_b64=phone_request_spki, protection='strongbox'):
        return consent_fields(lvl, chain_id, device_b64, request_b64, protection, device_key=device_b, request_key=request_b)

    consent_r, consent_s = low_s_sign(device_b.d, join_payload(level, account, phone_spki, phone_request_spki, 'strongbox', good_consent['nonce']))
    other_nonce = b64url(hashlib.sha256(b'account consent other nonce').digest()[:16])

    def adding_phone(consent):
        return after(1, 'add-device', phone_fields + consent, device_a)

    genesis_fields = device_fields(device_a, request_a, 'Laptop', 'hardware') + [('level', level)]
    genesis_consent = dict(consent_fields(level, account, b64url(device_a.spki), b64url(request_a.spki), 'hardware'))
    reset_fields = device_fields(device_x, request_x, 'Tablet', 'hardware') + [('cancelled', '1')]
    consent_refused = [
        ('add-device without consent', adding_phone(no_consent), 'AddedKeyDidNotConsent', 1),
        ("add-device with only the device key's signature", adding_phone([('nonce', good_consent['nonce']), ('devicesig', good_consent['devicesig']), ('requestsig', '')]),
         'AddedKeyDidNotConsent', 1),
        ("add-device with only the request key's signature", adding_phone([('nonce', good_consent['nonce']), ('devicesig', ''), ('requestsig', good_consent['requestsig'])]),
         'AddedKeyDidNotConsent', 1),
        ('a consent signed for another chain id', adding_phone(signed_for(chain_id=device_x.fingerprint())), 'AddedKeyDidNotConsent', 1),
        ('a consent signed for another level', adding_phone(signed_for(lvl='test')), 'AddedKeyDidNotConsent', 1),
        ('a consent signed for another device key', adding_phone(signed_for(device_b64=b64url(device_x.spki))), 'AddedKeyDidNotConsent', 1),
        ('a consent signed for another request key', adding_phone(signed_for(request_b64=b64url(request_x.spki))), 'AddedKeyDidNotConsent', 1),
        ('a consent signed for another protection', adding_phone(signed_for(protection='hardware')), 'AddedKeyDidNotConsent', 1),
        ("an entry nonce that is not the consent's", adding_phone([('nonce', other_nonce), ('devicesig', good_consent['devicesig']), ('requestsig', good_consent['requestsig'])]),
         'AddedKeyDidNotConsent', 1),
        ('the high-S twin of a consent signature', adding_phone([('nonce', good_consent['nonce']), ('devicesig', b64url(der(consent_r, N - consent_s))),
                                                                ('requestsig', good_consent['requestsig'])]), 'NonCanonicalSignature', 1),
        ('genesis without consent', [entry(0, '', 'genesis', genesis_fields + no_consent, device_a)['envelope']], 'AddedKeyDidNotConsent', 0),
        ("genesis with only the device key's signature", [entry(0, '', 'genesis', genesis_fields + [('nonce', genesis_consent['nonce']), ('devicesig', genesis_consent['devicesig']),
                                                                                                    ('requestsig', '')], device_a)['envelope']], 'AddedKeyDidNotConsent', 0),
        ('reset-devices without consent, refused for it before part C', after(2, 'reset-devices', reset_fields + no_consent, device_b), 'AddedKeyDidNotConsent', 2),
        ('reset-devices with consent, refused as not yet supported (bam.protocol#253)', after(2, 'reset-devices', reset_fields, device_b), 'NotYetSupported', 2),
    ]

    def one_wrong(fields, chain_id, which, by=None, over_nonce=None):
        """The entry's own consent with exactly one signature wrong: made by another key (`by`), or by the right key over
        the payload for another nonce (`over_nonce`). The payload the entry names, and the other signature, are right."""
        values = dict(fields)
        good = dict(consent_fields(values.get('level', level), chain_id, values['device'], values['request'], values['protection']))
        key = by or ACCOUNT_KEYS[values['device' if which == 'devicesig' else 'request']]
        payload = join_payload(values.get('level', level), chain_id, values['device'], values['request'], values['protection'], over_nonce or good['nonce'])
        good[which] = b64url(der(*low_s_sign(key.d, payload)))
        return [('nonce', good['nonce']), ('devicesig', good['devicesig']), ('requestsig', good['requestsig'])]

    consent_refused += [
        ('add-device whose device signature is by another key', adding_phone(one_wrong(phone_fields, account, 'devicesig', by=device_x)), 'AddedKeyDidNotConsent', 1),
        ('add-device whose request signature is by another key', adding_phone(one_wrong(phone_fields, account, 'requestsig', by=request_x)), 'AddedKeyDidNotConsent', 1),
        ('add-device whose device signature is over another payload', adding_phone(one_wrong(phone_fields, account, 'devicesig', over_nonce=other_nonce)),
         'AddedKeyDidNotConsent', 1),
        ('add-device whose request signature is over another payload', adding_phone(one_wrong(phone_fields, account, 'requestsig', over_nonce=other_nonce)),
         'AddedKeyDidNotConsent', 1),
        ('genesis whose device signature is by another key', [entry(0, '', 'genesis', genesis_fields + one_wrong(genesis_fields, account, 'devicesig', by=device_x), device_a)['envelope']],
         'AddedKeyDidNotConsent', 0),
        ('genesis whose request signature is by another key', [entry(0, '', 'genesis', genesis_fields + one_wrong(genesis_fields, account, 'requestsig', by=request_x), device_a)['envelope']],
         'AddedKeyDidNotConsent', 0),
        ('reset-devices whose device signature is by another key', after(2, 'reset-devices', reset_fields + one_wrong(reset_fields, account, 'devicesig', by=device_s), device_b),
         'AddedKeyDidNotConsent', 2),
        ('reset-devices whose request signature is by another key', after(2, 'reset-devices', reset_fields + one_wrong(reset_fields, account, 'requestsig', by=request_s), device_b),
         'AddedKeyDidNotConsent', 2),
    ]
    refused = [
        ('a Software key signs add-device', after(5, 'add-device', device_fields(device_x, request_x, 'Tablet', 'hardware'), device_s),
         'SoftwareKeyCannotAddDevice', 5),
        ('a Software key removes a Hardware key', after(5, 'remove-device', [('fingerprint', device_a.fingerprint()), ('reason', 'retired'), ('since', '')], device_s),
         'SoftwareKeyCannotRemoveHardware', 5),
        ('a Software key marks a Hardware key compromised', after(8, 'mark-compromised', [('fingerprint', device_a.fingerprint()), ('since', str(since_a))], device_s),
         'SoftwareKeyCannotRemoveHardware', 8),
        ('a Software key marks a current Hardware key: the target lookup runs before D8', after(5, 'mark-compromised', [('fingerprint', device_a.fingerprint()), ('since', str(since_a))], device_s),
         'UnknownKey', 5),
        ('a Software key re-marks a compromised Hardware key with a later T: D8 runs before the tightening check', after(9, 'mark-compromised', [('fingerprint', device_a.fingerprint()), ('since', str(since_a + 1))], device_s),
         'SoftwareKeyCannotRemoveHardware', 9),
        ('a request key signs an entry', after(2, 'link', [('domaintag', domain_1), ('handletag', handle_1), ('nonce', nonce_1)], request_a),
         'RequestKeyCannotSign', 2),
        ('a removed device key signs an entry', after(8, 'link', [('domaintag', domain_1), ('handletag', handle_1), ('nonce', nonce_1)], device_a),
         'SignerNotCurrent', 8),
        ('a key that was never listed signs an entry', after(1, 'link', [('domaintag', domain_1), ('handletag', handle_1), ('nonce', nonce_1)], device_x),
         'SignerNotCurrent', 1),
        ('prev is not the hash of the envelope before', after(1, 'add-device', device_fields(device_b, request_b, 'Phone', 'strongbox'), device_a, prev_override='0' * 64),
         'BadPrev', 1),
        ('a gap in seq', [chain[0]['envelope'], chain[1]['envelope'], chain[3]['envelope']], 'SeqOutOfOrder', 2),
        ('the signature is not by the signer', [chain[0]['envelope'], envelope_der(swapped, der(r, s_))], 'BadSignature', 1),
        ('a removed key is added again', after(8, 'add-device', device_fields(device_a, request_a, 'Laptop', 'hardware'), device_b),
         'KeyAlreadyListed', 8),
        ('mark-compromised would loosen a removal', after(9, 'mark-compromised', [('fingerprint', device_a.fingerprint()), ('since', str(since_a + 1))], device_b),
         'WouldLoosenRemoval', 9),
        ('remove-device names a key that is not current', after(8, 'remove-device', [('fingerprint', device_a.fingerprint()), ('reason', 'retired'), ('since', '')], device_b),
         'UnknownKey', 8),
        ('unlink names a domain that is not linked', after(7, 'unlink', [('domaintag', domain_1)], device_b), 'DomainNotLinked', 7),
        ('the high-S twin of a valid signature', [chain[0]['envelope'], high_s_twin], 'NonCanonicalSignature', 1),
        ('a signature integer with a needless leading zero', [chain[0]['envelope'], non_minimal], 'NonCanonicalSignature', 1),
        ('a test chain where a dev chain is expected', [entry(0, '', 'genesis', device_fields(device_a, request_a, 'Laptop', 'hardware') + [('level', 'test')], device_a)['envelope']],
         'WrongLevel', 0),
        ('a prod chain where a dev chain is expected', [entry(0, '', 'genesis', device_fields(device_a, request_a, 'Laptop', 'hardware') + [('level', 'prod')], device_a)['envelope']],
         'WrongLevel', 0),
    ] + consent_refused

    genesis_payload = chain[0]['payload'].decode()
    genesis_lines = genesis_payload.split('\n')
    swapped_lines = genesis_lines[:1] + [genesis_lines[2], genesis_lines[1]] + genesis_lines[3:]
    malformed_payloads = [
        ('fields out of order', '\n'.join(swapped_lines)),
        ('seq with a leading zero', chain[1]['payload'].decode().replace('\nseq:1\n', '\nseq:01\n')),
        ('an unknown op', chain[6]['payload'].decode().replace('\nop:unlink\n', '\nop:forget\n')),
        ('a line after signer', genesis_payload + '\nnote:hello'),
        ('no signer line', '\n'.join(genesis_lines[:-1])),
        ('an account in upper case', genesis_payload.replace('account:' + account, 'account:' + account.upper())),
        ('prev set at seq 0', genesis_payload.replace('\nprev:\n', '\nprev:' + '0' * 64 + '\n')),
        ('a device key in compressed form', genesis_payload.replace(
            'device:' + b64url(device_a.spki),
            'device:' + b64url(SPKI_COMPRESSED + bytes([2 + (device_a.y & 1)]) + b32(device_a.x)))),
        ('a retired removal with a since time', chain[7]['payload'].decode().replace('\nsince:\n', '\nsince:1764460800\n')),
        ('the wrong tag', genesis_payload.replace(ACCOUNT_TAG, 'BAM-PROFILE-1', 1)),
        ('a name ending in a no-break space', genesis_payload.replace('\nname:Laptop\n', '\nname:Laptop' + chr(0xa0) + '\n')),
        ('a name with a line separator inside it', genesis_payload.replace('\nname:Laptop\n', '\nname:Lap' + chr(0x2028) + 'top\n')),
        ('a name with a paragraph separator inside it', genesis_payload.replace('\nname:Laptop\n', '\nname:Lap' + chr(0x2029) + 'top\n')),
        ('a name of 65 code points', genesis_payload.replace('\nname:Laptop\n', '\nname:' + '\U0001F511' * 65 + '\n')),
        ('genesis without a level', genesis_payload.replace('\nlevel:dev\n', '\n')),
        ('an unknown level', genesis_payload.replace('\nlevel:dev\n', '\nlevel:staging\n')),
        ('a level in upper case', genesis_payload.replace('\nlevel:dev\n', '\nlevel:Dev\n')),
        ('an empty level', genesis_payload.replace('\nlevel:dev\n', '\nlevel:\n')),
        ('a level on add-device', chain[1]['payload'].decode().replace('\nprotection:strongbox\n', '\nprotection:strongbox\nlevel:dev\n')),
        ('a level before protection', genesis_payload.replace('\nprotection:hardware\nlevel:dev\n', '\nlevel:dev\nprotection:hardware\n')),
        ('a level written twice', genesis_payload.replace('\nlevel:dev\n', '\nlevel:dev\nlevel:dev\n')),
        ('add-device without its consent lines', re.sub('\nnonce:[^\n]*\ndevicesig:[^\n]*\nrequestsig:[^\n]*\n', '\n', chain[1]['payload'].decode())),
        ('consent lines out of order', re.sub('\n(nonce:[^\n]*)\n(devicesig:[^\n]*)\n', '\n\\2\n\\1\n', chain[1]['payload'].decode())),
        ('a consent signature with base64 padding', chain[1]['payload'].decode().replace(
            'devicesig:' + chain[1]['fields']['devicesig'], 'devicesig:' + chain[1]['fields']['devicesig'] + '=')),
        ('a consent nonce shorter than 16 characters', chain[1]['payload'].decode().replace('nonce:' + chain[1]['fields']['nonce'], 'nonce:short')),
    ]

    genesis_envelope = chain[0]['envelope']
    malformed_envelopes = [
        ('cut short inside the last part', genesis_envelope[:-1]),
        ('a byte after the last part', genesis_envelope + b'\x00'),
        ('an unknown signature kind', genesis_envelope[:7] + b'\x03' + genesis_envelope[8:]),
        ('the wrong magic', b'BAMAKE2' + genesis_envelope[7:]),
        ('an empty part', ENVELOPE_MAGIC + b'\x01' + (0).to_bytes(4, 'big') + len(b'\x30').to_bytes(4, 'big') + b'\x30'),
    ]

    salt = hashlib.sha256(b'account salt rp').digest()[:16]
    # UP and UV set, a dev origin and a low S, as part C requires (bam.protocol#251). The payload is still the genesis.
    authenticator_data = hashlib.sha256(b'whoiam.is').digest() + b'\x05' + (0).to_bytes(4, 'big')
    client_data = b'{"type":"webauthn.get","challenge":"' + b64url(hashlib.sha256(chain[0]['payload']).digest()).encode() + b'","origin":"https://dev.whoiam.is","crossOrigin":false}'
    webauthn_signature = der(*low_s_sign(recovery.d, authenticator_data + hashlib.sha256(client_data).digest()))

    def status(fingerprint, kind, role, added, reason=None, since=None, removed=None):
        return {'fingerprint': fingerprint, 'kind': kind, 'role': role, 'addedSeq': added, 'reason': reason,
                'compromisedSince': since, 'removedSeq': removed}

    def chain_ref_der(account_hex, seq, hash_hex):
        body = b'\x04\x20' + bytes.fromhex(account_hex) + der_integer(seq) + b'\x04\x20' + bytes.fromhex(hash_hex)
        assert len(body) < 128
        return b'\x30' + bytes([len(body)]) + body

    def chain_ref(name, account_hex, seq, hash_hex, key, role, resolution):
        return {'name': name, 'accountId': account_hex, 'seq': seq, 'envelopeHash': hash_hex,
                'derHex': chain_ref_der(account_hex, seq, hash_hex).hex(), 'keyFingerprint': key.fingerprint(),
                'role': role, 'resolution': resolution}

    other_account = device_x.fingerprint()
    chain_refs = [
        chain_ref('the genesis device key, since removed, still resolves', account, 0, chain[0]['hash'], device_a, 'Device', 'Resolved'),
        chain_ref('the genesis request key, listed by the same entry', account, 0, chain[0]['hash'], request_a, 'Request', 'Resolved'),
        chain_ref('a device added at seq 1', account, 1, chain[1]['hash'], device_b, 'Device', 'Resolved'),
        chain_ref('a request key named as a device key', account, 1, chain[1]['hash'], request_b, 'Device', 'KeyNotListedThere'),
        chain_ref('a key named at an entry that did not list it', account, 0, chain[0]['hash'], device_b, 'Device', 'KeyNotListedThere'),
        chain_ref('a key the chain never listed', account, 0, chain[0]['hash'], device_x, 'Device', 'KeyNotListedThere'),
        chain_ref('the wrong envelope hash', account, 1, chain[0]['hash'], device_b, 'Device', 'HashMismatch'),
        chain_ref('a seq past the head', account, len(chain), chain[0]['hash'], device_b, 'Device', 'NoSuchEntry'),
        chain_ref('the largest seq, 2^53 - 1, encodes and finds no entry', account, (1 << 53) - 1, chain[0]['hash'], device_b, 'Device', 'NoSuchEntry'),
        chain_ref('another account', other_account, 0, chain[0]['hash'], device_a, 'Device', 'WrongAccount'),
    ]
    good_ref = chain_ref_der(account, 1, chain[1]['hash'])
    malformed_chain_refs = [
        ('a byte after the sequence', good_ref + b'\x00'),
        ('a seq with a needless leading zero', b'\x30' + bytes([good_ref[1] + 1]) + good_ref[2:36] + b'\x02\x02\x00\x01' + good_ref[39:]),
        ('a negative seq', b'\x30' + bytes([good_ref[1]]) + good_ref[2:36] + b'\x02\x01\xff' + good_ref[39:]),
        ('a seq past 2^53 - 1', chain_ref_der(account, 1 << 53, chain[1]['hash'])),
        ('a 31-byte account id', b'\x30' + bytes([good_ref[1] - 1]) + b'\x04\x1f' + good_ref[4:35] + good_ref[36:]),
        ('a long-form length where the short form fits', b'\x30\x81' + bytes([good_ref[1]]) + good_ref[2:]),
        ('a fourth field', b'\x30' + bytes([good_ref[1] + 3]) + good_ref[2:] + b'\x02\x01\x00'),
        ('a set instead of a sequence', b'\x31' + good_ref[1:]),
    ]

    write('account-key-chain.json', {
        'description': 'Account key chain vectors (bam.protocol#103; spec/account-key-chain.md). The chain verifies from '
                       'genesis; each entry gives its payload, envelope and hash, and the next entry carries that hash as '
                       'prev. The chain is a dev chain (genesis carries level:dev), so verify it, and every refused chain, expecting the '
                       'level dev. refusedChains are whole chains a verifier refuses, with the code and the position of the '
                       'entry refused. The keys are test keys: each private scalar is SHA-256("bam-wire test key: <name>") '
                       'reduced into [1, n-1]. Signatures use RFC 6979 nonces and are low-S strict DER, so this file is regenerated '
                       'byte for byte. Removing a key, or marking it compromised, never undoes an entry already in the '
                       'chain: compromisedSince governs only signatures made outside the chain, and an entry a stolen key '
                       'wrote is undone by a later entry.',
        'keys': [{'name': key.name, 'privateScalarHex': b32(key.d).hex(), 'spkiBase64Url': b64url(key.spki), 'fingerprint': key.fingerprint()}
                 for key in (device_a, request_a, device_b, request_b, device_s, request_s, device_x, request_x, recovery)],
        'accountId': account,
        'level': level,
        'chain': [{'seq': e['seq'], 'op': e['op'], 'signer': e['signer'], 'fields': e['fields'],
                   'payloadText': e['payload'].decode(), 'envelopeBase64': b64(e['envelope']), 'hash': e['hash']} for e in chain],
        'state': {
            'level': level,
            'headSeq': len(chain) - 1,
            'headHash': chain[-1]['hash'],
            'currentDevices': [device_b.fingerprint()],
            'recoveries': [{'rpTag': rp_tag, 'credentialBase64Url': b64url(credential)}],
            'linkedDomainTags': [domain_2],
            'keyStatus': [
                status(device_a.fingerprint(), 'Removed', 'Device', 0, 'Compromised', since_a, 7),
                status(request_a.fingerprint(), 'Removed', 'Request', 0, 'Compromised', since_a, 7),
                status(device_b.fingerprint(), 'Current', 'Device', 1),
                status(request_b.fingerprint(), 'Current', 'Request', 1),
                status(device_s.fingerprint(), 'Removed', 'Device', 4, 'Compromised', since_s, 9),
                status(request_s.fingerprint(), 'Removed', 'Request', 4, 'Compromised', since_s, 9),
                status(device_x.fingerprint(), 'Unknown', 'None', -1),
            ],
        },
        'refusedChains': [{'name': name, 'envelopesBase64': [b64(e) for e in envelopes], 'refusal': code, 'seq': seq}
                          for name, envelopes, code, seq in refused],
        'consent': {
            'note': 'The consent of each entry above that lists a device (bam.protocol#374): the BAM-ACCOUNT-JOIN-1 payload a '
                    'verifier rebuilds from the entry (the level genesis names, the account id as the chain id, the listed '
                    'device and request keys, their protection, and the entry nonce), which the entry devicesig and '
                    'requestsig sign with the listed device key and request key. Low-S strict DER, RFC 6979 nonces.',
            'tag': JOIN_TAG,
            'entries': [{'seq': e['seq'], 'op': e['op'], 'payloadText': join_payload(level, account, e['fields']['device'], e['fields']['request'],
                                                                                    e['fields']['protection'], e['fields']['nonce']).decode(),
                         'deviceSignatureBase64Url': e['fields']['devicesig'], 'requestSignatureBase64Url': e['fields']['requestsig']}
                        for e in chain if e['op'] in CONSENT_OPS],
        },
        'malformedPayloads': [{'name': name, 'payloadText': text} for name, text in malformed_payloads],
        'malformedEnvelopes': [{'name': name, 'envelopeBase64': b64(data)} for name, data in malformed_envelopes],
        'chainRef': {
            'note': 'The chainRef X.509 extension (spec/account-key-chain.md, "chainRef"): critical, under the OID below, '
                    'its value the DER of SEQUENCE { accountId OCTET STRING (32), seq INTEGER, envelopeHash OCTET STRING '
                    '(32) }. Each reference resolves against the chain above to the resolution given, for the key and '
                    'role named. Each malformed value is refused.',
            'oid': three_headz_oid(CERTIFICATE_EXTENSIONS_ARC, CHAIN_REF_ARC),
            'references': chain_refs,
            'malformed': [{'name': name, 'derHex': data.hex()} for name, data in malformed_chain_refs],
        },
        'webAuthnEnvelope': {
            'note': 'The byte layout of a passkey-signed (kind 2) envelope, and only that. Its signature is low-S, its '
                    'flags are UP and UV and its origin is a dev one, but its payload is the genesis above, which a '
                    'passkey may not sign (PasskeyCannotSign). Conforming passkey-signed entries, and one refused chain '
                    'for each rule, are in account-key-chain-passkeys.json (bam.protocol#251).',
            'payloadText': chain[0]['payload'].decode(),
            'authenticatorDataBase64': b64(authenticator_data),
            'clientDataJsonBase64': b64(client_data),
            'signatureBase64': b64(webauthn_signature),
            'rpId': 'whoiam.is',
            'saltHex': salt.hex(),
            'envelopeBase64': b64(envelope_webauthn(chain[0]['payload'], authenticator_data, client_data, webauthn_signature, 'whoiam.is', salt)),
        },
    })
    key_history(account, level, chain, refused, device_a, request_a, device_b, device_s, device_x, request_x, entry, device_fields)
    return {'account': account, 'device': device_b, 'request': request_b, 'entry': chain[1], 'chain_ref_der': chain_ref_der}


def account_key_chain_passkeys():
    """Passkey-signed entries (bam.protocol#251, part C slice C1): the WebAuthn envelope's one form and what a recovery
    passkey may sign at once. Written to its own file so the device-key chain above stays byte for byte as it was."""
    device_p, request_p = account_key('account passkey device p'), account_key('account passkey request p')
    device_q, request_q = account_key('account passkey device q'), account_key('account passkey request q')
    device_w, request_w = account_key('account passkey device w'), account_key('account passkey request w')
    recovery = account_key('account passkey recovery')
    stranger = account_key('account passkey stranger')
    account = device_p.fingerprint()
    rp_id, origin, level = 'whoiam.is', 'https://dev.whoiam.is', 'dev'
    salt = hashlib.sha256(b'account passkey salt').digest()[:16]
    rp_tag = hmac.new(salt, rp_id.encode(), hashlib.sha256).hexdigest()
    credential = hashlib.sha256(b'account passkey credential').digest()[:16]
    passkey_signer = 'passkey:' + rp_id + ':' + b64url(credential)
    since_q = 1764633600
    up_uv = 0x05

    def device_fields(device, request, name, protection):
        return [('device', b64url(device.spki)), ('request', b64url(request.spki)), ('name', name), ('protection', protection)]

    def payload_of(seq, prev, op, fields, signer_line):
        lines = ['account:' + account, 'seq:' + str(seq), 'prev:' + prev, 'op:' + op]
        lines += [key + ':' + value for key, value in fields]
        lines.append('signer:' + signer_line)
        return account_payload(lines)

    def made(seq, op, fields, signer_line, payload, envelope):
        return {'seq': seq, 'op': op, 'signer': signer_line, 'fields': dict(fields), 'payload': payload,
                'envelope': envelope, 'hash': hashlib.sha256(envelope).hexdigest()}

    def device_entry(seq, prev, op, fields, signer):
        fields = with_consent(op, fields, account)
        payload = payload_of(seq, prev, op, fields, signer.fingerprint())
        return made(seq, op, fields, signer.fingerprint(), payload, envelope_der(payload, der(*low_s_sign(signer.d, payload))))

    def client_data_json(payload, kind='webauthn.get', challenge=None, client_origin=origin, cross_origin=False, extra=b''):
        challenge = b64url(hashlib.sha256(payload).digest()) if challenge is None else challenge
        return (b'{"type":"' + kind.encode() + b'","challenge":"' + challenge.encode() + b'","origin":"' + client_origin.encode()
                + b'","crossOrigin":' + (b'true' if cross_origin else b'false') + extra + b'}')

    def authenticator_data(rp_hash_of=rp_id, flags=up_uv, tail=b''):
        return hashlib.sha256(rp_hash_of.encode()).digest() + bytes([flags]) + (0).to_bytes(4, 'big') + tail

    def passkey_entry(seq, prev, op, fields, signer_line=passkey_signer, key=recovery, envelope_rp_id=rp_id, envelope_salt=salt,
                      client=None, authenticator=None, high_s=False, padded=False, der_envelope=False):
        fields = with_consent(op, fields, account)
        payload = payload_of(seq, prev, op, fields, signer_line)
        cdj = client(payload) if client else client_data_json(payload)
        ad = authenticator if authenticator is not None else authenticator_data()
        if der_envelope:
            return made(seq, op, fields, signer_line, payload, envelope_der(payload, der(*low_s_sign(key.d, payload))))
        r, s_ = low_s_sign(key.d, ad + hashlib.sha256(cdj).digest())
        if high_s:
            s_ = N - s_
        signature = der(r, s_)
        if padded:
            minimal_r = der_integer(r)[2:]
            padded_r = b'\x02' + bytes([len(minimal_r) + 1]) + b'\x00' + minimal_r
            s_part = der_integer(s_)
            signature = bytes([0x30, len(padded_r) + len(s_part)]) + padded_r + s_part
        return made(seq, op, fields, signer_line, payload, envelope_webauthn(payload, ad, cdj, signature, envelope_rp_id, envelope_salt))

    def run(steps):
        """Builds a chain from (kind, op, fields, extra) steps; returns the made entries."""
        out, prev = [], ''
        for seq, (kind, op, fields, extra) in enumerate(steps):
            e = device_entry(seq, prev, op, fields, extra) if kind == 'device' else passkey_entry(seq, prev, op, fields, **extra)
            out.append(e)
            prev = e['hash']
        return out

    recovery_fields = [('rptag', rp_tag), ('credential', b64url(credential)), ('cosekey', b64url(cose_ec2(recovery)))]
    remove_q = [('fingerprint', device_q.fingerprint()), ('reason', 'compromised'), ('since', str(since_q))]
    prefix = [
        ('device', 'genesis', device_fields(device_p, request_p, 'Laptop', 'hardware') + [('level', level)], device_p),
        ('device', 'add-device', device_fields(device_q, request_q, 'Phone', 'strongbox'), device_p),
        ('device', 'add-device', device_fields(device_w, request_w, 'Browser', 'software'), device_q),
        ('device', 'add-recovery', recovery_fields, device_q),
    ]
    steps = prefix + [
        ('passkey', 'remove-device', remove_q, {}),
        ('passkey', 'mark-compromised', [('fingerprint', device_q.fingerprint()), ('since', str(since_q - 3600))], {}),
    ]
    chain = run(steps)

    def after_prefix(op, fields, **extra):
        return [e['envelope'] for e in chain[:4]] + [passkey_entry(4, chain[3]['hash'], op, fields, **extra)['envelope']]

    def device_after(count, op, fields, signer):
        return [e['envelope'] for e in chain[:count]] + [device_entry(count, chain[count - 1]['hash'], op, fields, signer)['envelope']]

    # An RSA key the COSE parser accepts (2048-bit odd modulus with the top bit set, e = 65537) but a recovery can't sign with.
    modulus = bytearray(b''.join(hashlib.sha256(b'account passkey rsa ' + bytes([i])).digest() for i in range(8)))
    modulus[0] |= 0x80
    modulus[-1] |= 0x01
    rsa_cose = bytes.fromhex('a4010303390100205901 00'.replace(' ', '')) + bytes(modulus) + bytes.fromhex('2143010001')

    last_device = run([
        ('device', 'genesis', device_fields(device_p, request_p, 'Laptop', 'hardware') + [('level', level)], device_p),
        ('device', 'add-device', device_fields(device_q, request_q, 'Phone', 'strongbox'), device_p),
        ('device', 'add-recovery', recovery_fields, device_q),
        ('device', 'remove-device', [('fingerprint', device_p.fingerprint()), ('reason', 'retired'), ('since', '')], device_q),
    ])
    last_device_refused = [e['envelope'] for e in last_device] + [
        passkey_entry(4, last_device[3]['hash'], 'remove-device', [('fingerprint', device_q.fingerprint()), ('reason', 'retired'), ('since', '')])['envelope']]

    other_salt = hashlib.sha256(b'account passkey other salt').digest()[:16]
    other_credential_signer = 'passkey:' + rp_id + ':' + b64url(hashlib.sha256(b'account passkey other credential').digest()[:16])
    link_fields = [('domaintag', tag('account passkey domain', 'bamapps.net')), ('handletag', tag('account passkey handle', 'ada')),
                   ('nonce', b64url(hashlib.sha256(b'account passkey nonce').digest()[:18]))]

    refused = [
        ('the high-S twin of the passkey signature', after_prefix('remove-device', remove_q, high_s=True), 'NonCanonicalSignature', 4),
        ('a passkey signature integer with a needless leading zero', after_prefix('remove-device', remove_q, padded=True), 'NonCanonicalSignature', 4),
        ('a passkey signature by a key that is not the recovery', after_prefix('remove-device', remove_q, key=stranger), 'BadSignature', 4),
        ('the challenge of another payload', after_prefix('remove-device', remove_q,
         client=lambda payload: client_data_json(payload, challenge=b64url(hashlib.sha256(b'another payload').digest()))), 'BadAssertion', 4),
        ('an origin the dev level does not allow', after_prefix('remove-device', remove_q,
         client=lambda payload: client_data_json(payload, client_origin='https://www.whoiam.is')), 'OriginNotAllowed', 4),
        ('crossOrigin true', after_prefix('remove-device', remove_q, client=lambda payload: client_data_json(payload, cross_origin=True)), 'BadAssertion', 4),
        ('the type webauthn.create', after_prefix('remove-device', remove_q, client=lambda payload: client_data_json(payload, kind='webauthn.create')), 'BadAssertion', 4),
        ('a repeated origin member', after_prefix('remove-device', remove_q,
         client=lambda payload: client_data_json(payload, extra=b',"origin":"https://evil.example"')), 'BadAssertion', 4),
        ('clientDataJSON that is not UTF-8', after_prefix('remove-device', remove_q,
         client=lambda payload: client_data_json(payload, extra=b',"x":"\xff"')), 'BadAssertion', 4),
        ('an rpIdHash for another RP id', after_prefix('remove-device', remove_q, authenticator=authenticator_data(rp_hash_of='bamapps.net')), 'BadAssertion', 4),
        ('UV clear', after_prefix('remove-device', remove_q, authenticator=authenticator_data(flags=0x01)), 'BadAssertion', 4),
        ('UP clear', after_prefix('remove-device', remove_q, authenticator=authenticator_data(flags=0x04)), 'BadAssertion', 4),
        ('AT set on an assertion', after_prefix('remove-device', remove_q, authenticator=authenticator_data(flags=up_uv | 0x40)), 'BadAssertion', 4),
        ('an extension block that is not a CBOR map', after_prefix('remove-device', remove_q, authenticator=authenticator_data(flags=up_uv | 0x80, tail=b'\x01')), 'BadAssertion', 4),
        ('a salt that misses the recovery tag', after_prefix('remove-device', remove_q, envelope_salt=other_salt), 'RpTagMismatch', 4),
        ('an envelope RP id that differs from the signer line', after_prefix('remove-device', remove_q, envelope_rp_id='bamapps.net'), 'BadAssertion', 4),
        ('an RP id the level does not allow', after_prefix('remove-device', remove_q,
         signer_line='passkey:example.com:' + b64url(credential), envelope_rp_id='example.com'), 'RpIdNotAllowed', 4),
        ('a credential that is not a listed recovery', after_prefix('remove-device', remove_q, signer_line=other_credential_signer), 'UnknownRecovery', 4),
        ('a passkey signer in a DER envelope', after_prefix('remove-device', remove_q, der_envelope=True), 'WrongSignatureKind', 4),
        ('a passkey removes the last current device', last_device_refused, 'PasskeyCannotRemoveLastDevice', 4),
        ('a passkey removes a key that is not current', after_prefix('remove-device', [('fingerprint', stranger.fingerprint()), ('reason', 'retired'), ('since', '')]),
         'UnknownKey', 4),
        ('a passkey marks a current key compromised', after_prefix('mark-compromised', [('fingerprint', device_q.fingerprint()), ('since', str(since_q))]),
         'UnknownKey', 4),
        ('a passkey signs link', after_prefix('link', link_fields), 'PasskeyCannotSign', 4),
        ('a passkey signs add-recovery', after_prefix('add-recovery', [('rptag', tag('account passkey other rp', rp_id)), ('credential', b64url(credential)),
                                                                      ('cosekey', b64url(cose_ec2(stranger)))]), 'PasskeyCannotSign', 4),
        ('a passkey signs remove-recovery', after_prefix('remove-recovery', [('rptag', rp_tag), ('credential', b64url(credential))]), 'PasskeyCannotSign', 4),
        ('a passkey signs add-device, a delayed entry not yet supported', after_prefix('add-device', device_fields(stranger, request_w, 'Tablet', 'hardware')),
         'NotYetSupported', 4),
        ('a Software key signs add-recovery', device_after(3, 'add-recovery', recovery_fields, device_w), 'SoftwareKeyCannotChangeRecovery', 3),
        ('a Software key signs remove-recovery', device_after(4, 'remove-recovery', [('rptag', rp_tag), ('credential', b64url(credential))], device_w),
         'SoftwareKeyCannotChangeRecovery', 4),
        ('an RS256 recovery key', device_after(3, 'add-recovery', [('rptag', rp_tag), ('credential', b64url(credential)), ('cosekey', b64url(rsa_cose))], device_q),
         'UnsupportedRecoveryKey', 3),
    ]

    def status(fingerprint, kind, role, added, reason=None, since=None, removed=None):
        return {'fingerprint': fingerprint, 'kind': kind, 'role': role, 'addedSeq': added, 'reason': reason,
                'compromisedSince': since, 'removedSeq': removed}

    write('account-key-chain-passkeys.json', {
        'description': 'Passkey-signed account key chain entries (bam.protocol#251; spec/account-key-chain.md, "Passkey-signed entries"). '
                       'Verify the chain, and every refused chain, as a dev chain with the relying-party policy below: the '
                       'chain verifies to the state given, and each refused chain is refused with the code and position given. '
                       'A WebAuthn envelope has one form: its signature is low-S strict DER over authenticatorData || '
                       'SHA-256(clientDataJSON), its challenge is base64url SHA-256 of the payload, and HMAC-SHA256(salt, RP id) '
                       'is the listed recovery\'s rptag. The keys are test keys, as in account-key-chain.json.',
        'relyingPartyPolicy': {'level': level, 'relyingParties': [{'rpId': rp_id, 'origins': [origin]}]},
        'keys': [{'name': key.name, 'privateScalarHex': b32(key.d).hex(), 'spkiBase64Url': b64url(key.spki), 'fingerprint': key.fingerprint()}
                 for key in (device_p, request_p, device_q, request_q, device_w, request_w, recovery, stranger)],
        'recovery': {'rpId': rp_id, 'rpTag': rp_tag, 'saltHex': salt.hex(), 'credentialBase64Url': b64url(credential),
                     'coseKeyBase64Url': b64url(cose_ec2(recovery)), 'origin': origin},
        'accountId': account,
        'level': level,
        'chain': [{'seq': e['seq'], 'op': e['op'], 'signer': e['signer'], 'fields': e['fields'],
                   'payloadText': e['payload'].decode(), 'envelopeBase64': b64(e['envelope']), 'hash': e['hash']} for e in chain],
        'state': {
            'level': level,
            'headSeq': len(chain) - 1,
            'headHash': chain[-1]['hash'],
            'currentDevices': sorted([device_p.fingerprint(), device_w.fingerprint()]),
            'recoveries': [{'rpTag': rp_tag, 'credentialBase64Url': b64url(credential)}],
            'keyStatus': [
                status(device_p.fingerprint(), 'Current', 'Device', 0),
                status(device_q.fingerprint(), 'Removed', 'Device', 1, 'Compromised', since_q - 3600, 4),
                status(request_q.fingerprint(), 'Removed', 'Request', 1, 'Compromised', since_q - 3600, 4),
                status(device_w.fingerprint(), 'Current', 'Device', 2),
            ],
        },
        'refusedChains': [{'name': name, 'envelopesBase64': [b64(e) for e in envelopes], 'refusal': code, 'seq': seq}
                          for name, envelopes, code, seq in refused],
    })


def account_key_chain_push():
    """The push rules (bam.protocol#252, part C slice C3): pairs of an accepted chain and a pushed one with the result a
    domain gives, and the settle entries the verifier refuses. Written to its own file so the chains above stay byte for
    byte as they were."""
    laptop, laptop_r = account_key('account push laptop'), account_key('account push laptop request')
    phone, phone_r = account_key('account push phone'), account_key('account push phone request')
    recovery, thief = account_key('account push recovery'), account_key('account push thief')
    second = account_key('account push second recovery')
    account = laptop.fingerprint()
    rp_id, origin, level = 'whoiam.is', 'https://dev.whoiam.is', 'dev'
    since = 1764633600

    def passkey(key, label):
        salt = hashlib.sha256(b'account push salt ' + label).digest()[:16]
        credential = hashlib.sha256(b'account push credential ' + label).digest()[:16]
        return {'key': key, 'salt': salt, 'credential': credential, 'rpTag': hmac.new(salt, rp_id.encode(), hashlib.sha256).hexdigest(),
                'signer': 'passkey:' + rp_id + ':' + b64url(credential)}

    shared, stolen = passkey(recovery, b'recovery'), passkey(thief, b'thief')
    other = passkey(second, b'second recovery')
    # The thief's key under the shared passkey's public credential id: once with a fresh salt, once with the shared rptag.
    clone = dict(passkey(thief, b'clone'), credential=shared['credential'], signer=shared['signer'])
    same_tag = dict(shared, key=thief)

    def recovery_fields(p):
        return [('rptag', p['rpTag']), ('credential', b64url(p['credential'])), ('cosekey', b64url(cose_ec2(p['key'])))]

    def payload_of(seq, prev, op, fields, signer_line, account_id=None):
        fields = with_consent(op, fields, account_id or account)
        lines = ['account:' + (account_id or account), 'seq:' + str(seq), 'prev:' + prev, 'op:' + op]
        lines += [key + ':' + value for key, value in fields]
        lines.append('signer:' + signer_line)
        return account_payload(lines)

    def device(op, fields, signer, account_id=None):
        def make(seq, prev):
            payload = payload_of(seq, prev, op, fields, signer.fingerprint(), account_id)
            return envelope_der(payload, der(*low_s_sign(signer.d, payload)))
        return make

    def by_passkey(op, fields, p):
        def make(seq, prev):
            payload = payload_of(seq, prev, op, fields, p['signer'])
            client = (b'{"type":"webauthn.get","challenge":"' + b64url(hashlib.sha256(payload).digest()).encode() + b'","origin":"'
                      + origin.encode() + b'","crossOrigin":false}')
            authenticator = hashlib.sha256(rp_id.encode()).digest() + bytes([0x05]) + (0).to_bytes(4, 'big')
            signature = der(*low_s_sign(p['key'].d, authenticator + hashlib.sha256(client).digest()))
            return envelope_webauthn(payload, authenticator, client, signature, rp_id, p['salt'])
        return make

    def chain(*steps):
        out, prev = [], ''
        for seq, step in enumerate(steps):
            envelope = step(seq, prev)
            out.append(envelope)
            prev = hashlib.sha256(envelope).hexdigest()
        return out

    def h(envelope):
        return hashlib.sha256(envelope).hexdigest()

    def link_by(label, signer):
        return device('link', [('domaintag', tag('account push domain', label)), ('handletag', tag('account push handle', label)),
                               ('nonce', 'link-nonce-0000000001')], signer)

    start = [
        device('genesis', [('device', b64url(laptop.spki)), ('request', b64url(laptop_r.spki)), ('name', 'Laptop'), ('protection', 'hardware'),
                           ('level', level)], laptop),
        device('add-device', [('device', b64url(phone.spki)), ('request', b64url(phone_r.spki)), ('name', 'Phone'), ('protection', 'strongbox')], laptop),
        device('add-recovery', recovery_fields(shared), laptop),
    ]

    def settle(fork_seq, discarded, p=shared):
        return by_passkey('settle', [('forkseq', str(fork_seq)), ('discarded', discarded)], p)

    held = chain(*start, link_by('laptop', laptop))
    pushed = chain(*start, link_by('phone', phone))
    longer = chain(*start, link_by('laptop', laptop), link_by('longer', laptop))
    removed_laptop = chain(*start, device('remove-device', [('fingerprint', laptop.fingerprint()), ('reason', 'compromised'), ('since', str(since))], phone))
    stolen_laptop = chain(*start, link_by('stolen laptop', laptop))
    settled = chain(*start, link_by('phone', phone), settle(3, h(held[3])))
    own_passkey = chain(*start, link_by('phone', phone), device('add-recovery', recovery_fields(stolen), phone), settle(3, h(held[3]), stolen))
    readded = chain(*start, link_by('phone', phone), device('remove-recovery', recovery_fields(shared)[:2], phone),
                    device('add-recovery', recovery_fields(shared), phone), settle(3, h(held[3])))
    held_removed = chain(*start, device('remove-recovery', recovery_fields(shared)[:2], laptop))
    after_removal = chain(*start, link_by('phone', phone), settle(3, h(held_removed[3])))
    wrong_entry = chain(*start, link_by('phone', phone), settle(3, tag('account push', 'some other entry')))
    owner_laptop = chain(*start, link_by('owner laptop', laptop), settle(3, h(removed_laptop[3])))
    start2 = start + [device('add-recovery', recovery_fields(other), laptop)]
    laptop2 = chain(*start2, link_by('laptop', laptop))
    phone2 = chain(*start2, link_by('phone', phone))
    settled_laptop2 = chain(*start2, link_by('laptop', laptop), settle(4, h(phone2[4])))
    settled_phone2 = chain(*start2, link_by('phone', phone), settle(4, h(laptop2[4]), other))
    sibling2 = chain(*start2, link_by('fresh sibling', phone), settle(4, h(laptop2[4]), other))
    start3 = start2 + [link_by('shared', laptop)]
    phone3 = chain(*start3, link_by('phone', phone))
    settled_laptop3 = chain(*start3, link_by('laptop', laptop), settle(5, h(phone3[5])))
    earlier = chain(*start2, link_by('earlier fork', phone), settle(4, h(settled_laptop3[4]), other))
    fresh_salt = chain(*start, link_by('phone', phone), device('add-recovery', recovery_fields(clone), phone), settle(3, h(held[3]), clone))
    relisted_at_fork = chain(*start, device('remove-recovery', recovery_fields(shared)[:2], phone),
                             device('add-recovery', recovery_fields(same_tag), phone), settle(3, h(held[3]), same_tag))
    held_with_clone = chain(*start, link_by('laptop', laptop), device('add-recovery', recovery_fields(clone), laptop), settle(3, h(pushed[3]), clone))
    real_settle = chain(*start, link_by('phone', phone), settle(3, h(held_with_clone[3])))
    clone_then_real = chain(*start, link_by('phone', phone), device('add-recovery', recovery_fields(clone), phone), settle(3, h(held[3])))
    settle_then_remove = chain(*start, link_by('phone', phone), settle(3, h(held[3])), device('remove-recovery', recovery_fields(shared)[:2], phone))
    held_settle_then_remove = chain(*start2, link_by('laptop', laptop), settle(4, h(phone2[4])), device('remove-recovery', recovery_fields(shared)[:2], laptop))
    restarted = chain(device('genesis', [('device', b64url(laptop.spki)), ('request', b64url(laptop_r.spki)), ('name', 'Laptop started over'),
                                         ('protection', 'hardware'), ('level', level)], laptop), *start[1:])
    other_account = chain(device('genesis', [('device', b64url(phone.spki)), ('request', b64url(phone_r.spki)), ('name', 'Phone'),
                                             ('protection', 'strongbox'), ('level', level)], phone, phone.fingerprint()))
    shared4 = start + [link_by('shared', laptop)]
    held4 = chain(*shared4, link_by('held at 4', laptop))
    wrong_fork_seq = chain(*shared4, link_by('pushed at 4', phone), link_by('pushed at 5', phone), settle(5, h(held4[4])))
    pushed4 = chain(*shared4, link_by('pushed at 4', phone))
    held_relisted = chain(*shared4, device('remove-recovery', recovery_fields(shared)[:2], phone),
                          device('add-recovery', recovery_fields(same_tag), phone), settle(4, h(pushed4[4]), same_tag))
    pushed_settles = chain(*shared4, link_by('pushed at 4', phone), settle(4, h(held_relisted[4])))
    settle_at_fork = chain(*start3, settle(4, tag('account push', 'some other entry')))
    past_settle = chain(*start3, link_by('phone', phone), settle(5, h(settle_at_fork[5]), other))

    def pair(name, accepted, pushed_chain, expect):
        return {'name': name, 'acceptedBase64': [b64(e) for e in accepted], 'pushedBase64': [b64(e) for e in pushed_chain], 'expect': expect}

    pairs = [
        pair('the same chain', held, held, {'result': 'AlreadyHeld'}),
        pair('a longer chain', held, longer, {'result': 'Extended', 'firstNewSeq': 4, 'headSeq': 4}),
        pair('a shorter chain', longer, held, {'result': 'Behind'}),
        pair('a first push', [], held, {'result': 'Extended', 'firstNewSeq': 0, 'headSeq': 3}),
        pair('a removed key rewrites seq 3', removed_laptop, stolen_laptop,
             {'result': 'ConflictBelowHead', 'seq': 3, 'envelopeHash': h(stolen_laptop[3]), 'signer': laptop.fingerprint()}),
        pair('two current devices write seq 3', held, pushed, {'result': 'Fork', 'forkSeq': 3, 'heldBranch': [h(held[3])], 'pushedBranch': [h(pushed[3])]}),
        pair('a recovery both branches list settles the fork', held, settled,
             {'result': 'Settled', 'forkSeq': 3, 'discardedBranch': [h(held[3])], 'headSeq': 4}),
        pair('the discarded branch pushed back', settled, held,
             {'result': 'Fork', 'forkSeq': 3, 'heldBranch': [h(e) for e in settled[3:]], 'pushedBranch': [h(held[3])]}),
        pair('a settle by a passkey listed only on the pushed branch', held, own_passkey,
             {'result': 'Fork', 'forkSeq': 3, 'heldBranch': [h(held[3])], 'pushedBranch': [h(e) for e in own_passkey[3:]]}),
        pair('a settle by the shared passkey after the pushed branch re-added it', held, readded,
             {'result': 'Fork', 'forkSeq': 3, 'heldBranch': [h(held[3])], 'pushedBranch': [h(e) for e in readded[3:]]}),
        pair('a settle by a passkey the held branch removed after the fork', held_removed, after_removal,
             {'result': 'Settled', 'forkSeq': 3, 'discardedBranch': [h(held_removed[3])], 'headSeq': 4}),
        pair('a settle naming another entry', held, wrong_entry,
             {'result': 'Fork', 'forkSeq': 3, 'heldBranch': [h(held[3])], 'pushedBranch': [h(e) for e in wrong_entry[3:]]}),
        pair('a shared-passkey settle beats a device the held branch removed at the fork', removed_laptop, owner_laptop,
             {'result': 'Settled', 'forkSeq': 3, 'discardedBranch': [h(removed_laptop[3])], 'headSeq': 4}),
        pair('a settled fork against a second shared passkey\'s settle', settled_laptop2, settled_phone2,
             {'result': 'Fork', 'forkSeq': 4, 'heldBranch': [h(e) for e in settled_laptop2[4:]], 'pushedBranch': [h(e) for e in settled_phone2[4:]]}),
        pair('a fresh sibling at a settled fork, settled by a second shared passkey', settled_laptop2, sibling2,
             {'result': 'Fork', 'forkSeq': 4, 'heldBranch': [h(e) for e in settled_laptop2[4:]], 'pushedBranch': [h(e) for e in sibling2[4:]]}),
        pair('a fork below a settled one, settled by a second shared passkey', settled_laptop3, earlier,
             {'result': 'Fork', 'forkSeq': 4, 'heldBranch': [h(e) for e in settled_laptop3[4:]], 'pushedBranch': [h(e) for e in earlier[4:]]}),
        pair('a settle by the shared credential id under a fresh salt and the thief\'s key', held, fresh_salt,
             {'result': 'Fork', 'forkSeq': 3, 'heldBranch': [h(held[3])], 'pushedBranch': [h(e) for e in fresh_salt[3:]]}),
        pair('a settle after removing the shared passkey at the fork and re-listing its rptag with the thief\'s key', held, relisted_at_fork,
             {'result': 'Fork', 'forkSeq': 3, 'heldBranch': [h(held[3])], 'pushedBranch': [h(e) for e in relisted_at_fork[3:]]}),
        pair('a clone\'s settle on the held branch doesn\'t stop the shared passkey settling', held_with_clone, real_settle,
             {'result': 'Settled', 'forkSeq': 3, 'discardedBranch': [h(e) for e in held_with_clone[3:]], 'headSeq': 4}),
        pair('a clone listed on the pushed branch doesn\'t stop the shared passkey\'s settle there', held, clone_then_real,
             {'result': 'Settled', 'forkSeq': 3, 'discardedBranch': [h(held[3])], 'headSeq': 5}),
        pair('a settle, then the owner removing its passkey on the same branch', held, settle_then_remove,
             {'result': 'Settled', 'forkSeq': 3, 'discardedBranch': [h(held[3])], 'headSeq': 5}),
        pair('a held settle, then the owner removing its passkey, against a second shared passkey\'s settle', held_settle_then_remove, settled_phone2,
             {'result': 'Fork', 'forkSeq': 4, 'heldBranch': [h(e) for e in held_settle_then_remove[4:]], 'pushedBranch': [h(e) for e in settled_phone2[4:]]}),
        pair('the same key starting the chain over', held, restarted,
             {'result': 'Fork', 'forkSeq': 0, 'heldBranch': [h(e) for e in held], 'pushedBranch': [h(e) for e in restarted]}),
        pair('another account\'s chain', held, other_account,
             {'result': 'Fork', 'forkSeq': 0, 'heldBranch': [h(e) for e in held], 'pushedBranch': [h(e) for e in other_account]}),
        pair('a settle naming a later seq than the fork, with the held entry at the fork', held4, wrong_fork_seq,
             {'result': 'Fork', 'forkSeq': 4, 'heldBranch': [h(held4[4])], 'pushedBranch': [h(e) for e in wrong_fork_seq[4:]]}),
        pair('a held settle by the shared rptag re-listed with the thief\'s key after the fork, against the shared passkey\'s settle', held_relisted, pushed_settles,
             {'result': 'Settled', 'forkSeq': 4, 'discardedBranch': [h(e) for e in held_relisted[4:]], 'headSeq': 5}),
        pair('a held settle at the fork seq itself, against a second shared passkey\'s settle', settle_at_fork, past_settle,
             {'result': 'Fork', 'forkSeq': 5, 'heldBranch': [h(settle_at_fork[5])], 'pushedBranch': [h(e) for e in past_settle[5:]]}),
    ]

    refused = [
        ('a device key signs settle', chain(*start, link_by('phone', phone), device('settle', [('forkseq', '3'), ('discarded', h(held[3]))], laptop)), 'BadSettle', 4),
        ('a settle names a fork at its own seq', chain(*start, link_by('phone', phone), settle(4, h(held[3]))), 'BadSettle', 4),
        ('a settle discards its own chain\'s entry', chain(*start, link_by('phone', phone), settle(3, h(pushed[3]))), 'BadSettle', 4),
        ('a settle names a fork at genesis', chain(*start, link_by('phone', phone), settle(0, h(held[0]))), 'MalformedEntry', 4),
    ]

    write('account-key-chain-push.json', {
        'description': 'The push rules (bam.protocol#252; spec/account-key-chain.md, "Pushing a chain"). For each pair, judge the pushed '
                       'chain against the accepted one, both as dev chains with the relying-party policy below, and get the result '
                       'given, with its fields. Each refused chain is refused with the code and position given when verified on its own. '
                       'The keys are test keys, as in account-key-chain.json.',
        'relyingPartyPolicy': {'level': level, 'relyingParties': [{'rpId': rp_id, 'origins': [origin]}]},
        'keys': [{'name': key.name, 'privateScalarHex': b32(key.d).hex(), 'spkiBase64Url': b64url(key.spki), 'fingerprint': key.fingerprint()}
                 for key in (laptop, laptop_r, phone, phone_r, recovery, thief, second)],
        'accountId': account,
        'level': level,
        'pairs': pairs,
        'refusedChains': [{'name': name, 'envelopesBase64': [b64(e) for e in envelopes], 'refusal': code, 'seq': seq}
                          for name, envelopes, code, seq in refused],
    })


# ---------------------------------------------------------------------------------------------------------------
# Key history (bam.protocol#124, spec/key-history.md)

def key_history_lines(chain, head):
    """Every key the chain listed up to `head`, each device key before its request key, with its status at `head`."""
    entries = chain[:head + 1]
    removals = {}
    for e in entries:
        if e['op'] == 'remove-device':
            since = int(e['fields']['since']) if e['fields']['since'] else None
            removals[e['fields']['fingerprint']] = {'reason': e['fields']['reason'], 'removedSeq': e['seq'], 'compromisedSince': since}
        elif e['op'] == 'mark-compromised':
            removals[e['fields']['fingerprint']]['reason'] = 'compromised'
            removals[e['fields']['fingerprint']]['compromisedSince'] = int(e['fields']['since'])
    lines = []
    for e in entries:
        if e['op'] not in ('genesis', 'add-device'):
            continue
        fields = e['fields']
        device_fp = hashlib.sha256(base64.urlsafe_b64decode(fields['device'] + '==')).hexdigest()
        request_fp = hashlib.sha256(base64.urlsafe_b64decode(fields['request'] + '==')).hexdigest()
        removal = removals.get(device_fp)
        for fingerprint, role in ((device_fp, 'device'), (request_fp, 'request')):
            lines.append({'fingerprint': fingerprint, 'role': role, 'name': fields['name'], 'protection': fields['protection'],
                          'addedSeq': e['seq'], 'removal': dict(removal) if removal else None})
    return lines


def key_history_document(level, account, chain, head, envelopes=None, lines=None, head_hash=None):
    return {'level': level, 'accountId': account, 'headSeq': head, 'headHash': head_hash or chain[head]['hash'],
            'envelopes': [b64(e) for e in (envelopes if envelopes is not None else [c['envelope'] for c in chain[:head + 1]])],
            'keys': lines if lines is not None else key_history_lines(chain, head)}


def compact(document):
    return json.dumps(document, separators=(',', ':'), ensure_ascii=True)


def key_history(account, level, chain, refused, device_a, request_a, device_b, device_s, device_x, request_x, entry, device_fields):
    def entry_for(device, request, lvl):
        return entry(0, '', 'genesis', device_fields(device, request, 'Tablet', 'hardware') + [('level', lvl)], device, device.fingerprint())

    documents = [
        ('genesis only: one device, both keys current', 0),
        ('a second device added: two devices current', 1),
        ('the genesis device retired at seq 7', 7),
        ('mark-compromised narrows the retired genesis device at seq 8; its removedSeq stays 7', 8),
        ('the head: a third device compromised since T at seq 9', 9),
    ]
    test_chain = [entry(0, '', 'genesis', device_fields(device_a, request_a, 'Laptop', 'hardware') + [('level', 'test')], device_a)]
    head = len(chain) - 1
    full = key_history_document(level, account, chain, head)

    def changed(edit):
        copy = json.loads(json.dumps(full))
        edit(copy)
        return compact(copy)

    def hide_compromise(d):
        d['keys'][4]['removal'] = None
        d['keys'][5]['removal'] = None

    def loosen(d):
        d['keys'][0]['removal'] = {'reason': 'retired', 'removedSeq': 7, 'compromisedSince': None}
        d['keys'][1]['removal'] = {'reason': 'retired', 'removedSeq': 7, 'compromisedSince': None}

    def rename(d):
        d['keys'][2]['name'] = 'Not my phone'

    def retired_with_since(d):
        d['keys'][0]['removal'] = {'reason': 'retired', 'removedSeq': 7, 'compromisedSince': 1}

    def lone_surrogate(d):
        d['keys'][0]['name'] = '\ud800'

    other_chain = [entry_for(device_x, request_x, level)]
    forked = chain[:7] + [None]
    forked_prev = chain[6]['hash']
    forked[7] = entry(7, forked_prev, 'remove-device', [('fingerprint', device_s.fingerprint()), ('reason', 'retired'), ('since', '')], device_b)
    bad_signature = next(envs for name, envs, code, seq in refused if name == 'the signature is not by the signer')
    refused_documents = [
        ('the key lines say a compromised device is current', changed(hide_compromise), 'ProjectionDisagrees'),
        ('the key lines say a compromised device was only retired', changed(loosen), 'ProjectionDisagrees'),
        ('a key line renames a device', changed(rename), 'ProjectionDisagrees'),
        ('headSeq is not the last entry', compact(dict(full, headSeq=head - 1)), 'ProjectionDisagrees'),
        ("headHash is not the last envelope's hash", compact(dict(full, headHash=chain[head - 1]['hash'])), 'ProjectionDisagrees'),
        ('the document names another account', compact(dict(full, accountId=device_x.fingerprint())), 'WrongAccount'),
        ('a test document, read at the dev level', compact(key_history_document('test', account, test_chain, 0)), 'WrongLevel'),
        ('a document that says dev over a test chain', compact(key_history_document(level, account, test_chain, 0)), 'Unverified'),
        ('an entry is left out', compact(key_history_document(level, account, chain, head, envelopes=[c['envelope'] for c in chain if c['seq'] != 7])), 'Unverified'),
        ('an envelope signed by another key', compact(key_history_document(level, account, chain, 1, envelopes=bad_signature)), 'Unverified'),
        ('not JSON', '{"level":"dev",', 'Malformed'),
        ('no keys field', compact({k: v for k, v in full.items() if k != 'keys'}), 'Malformed'),
        ('level written twice', compact(full).replace('{"level":"dev",', '{"level":"dev","level":"dev",', 1), 'Malformed'),
        ('an unknown level', compact(dict(full, level='staging')), 'Malformed'),
        ('a negative headSeq', compact(dict(full, headSeq=-1)), 'Malformed'),
        ('no envelopes', compact(dict(full, envelopes=[])), 'Malformed'),
        ('an envelope that is not base64', compact(dict(full, envelopes=['not base64!'] + full['envelopes'][1:])), 'Malformed'),
        ('a retired removal with a compromisedSince', changed(retired_with_since), 'Malformed'),
        ('an upper-case account id', compact(dict(full, accountId=account.upper())), 'Malformed'),
        ('a lone surrogate escape in a name', changed(lone_surrogate), 'Malformed'),
        ('an envelope with a line break inside its base64', compact(dict(full, envelopes=[full['envelopes'][0][:40] + '\n' + full['envelopes'][0][40:]] + full['envelopes'][1:])), 'Malformed'),
        ("another account's valid chain under the account asked for", compact(dict(key_history_document(level, device_x.fingerprint(), other_chain, 0), accountId=account)), 'WrongAccount'),
    ]
    # Invalid UTF-8 can't be written as JSON text, so this one is given as bytes.
    invalid_utf8 = compact(full).replace('"name":"Laptop"', '"name":"Lap@top"', 1).encode().replace(b'Lap@top', b'Lap' + bytes([0xFF]) + b'top', 1)
    write('key-history.json', {
        'description': 'Key history document vectors (bam.protocol#124; spec/key-history.md). Each document is the one a key '
                       'repository serves at GET /keys/{accountId}, over a prefix of the chain in account-key-chain.json. '
                       'A reader at the dev level (the chain is a dev chain) reads documentJson, re-verifies its envelopes '
                       'from genesis, projects them, and accepts the document only when its level, accountId, headSeq, '
                       'headHash and keys equal that projection. Each refusedDocuments entry is refused with the code given '
                       "(HttpAccountChainSource's AccountChainLookupRefusal). JSON is compared as data, not byte for byte.",
        'level': level,
        'accountId': account,
        'documents': [{'name': name, 'headSeq': h, 'documentJson': compact(key_history_document(level, account, chain, h))} for name, h in documents],
        'refusedDocuments': [{'name': name, 'documentJson': text, 'refusal': code} for name, text, code in refused_documents]
        + [{'name': 'invalid UTF-8 inside a name', 'documentBase64': b64(invalid_utf8), 'refusal': 'Malformed'}],
        'forkedDocument': {
            'note': 'A valid dev document for the same account that agrees with the chain through seq 6 and has a different '
                    'entry at seq 7. A reader that has verified the head 7, 8 or 9 document refuses it as Rewound, and one '
                    'that has verified it refuses those.',
            'documentJson': compact(key_history_document(level, account, forked, 7)),
        },
    })


# ---------------------------------------------------------------------------------------------------------------
# Content signature (bam.protocol#122, spec/content-signature.md)

CONTENT_TAG = 'BAM-CONTENT-1'
CONTENT_MAGIC = b'BAMCSE1'
INLINE_PREFIX = 'bam-signature:'
CONTENT_PART_MAX = 65536
CONTENT_RECEIPTS_MAX = 8
CONTENT_ENVELOPE_MAX = 262144


def der_tlv(tag, content):
    length = len(content)
    if length < 128:
        head = bytes([length])
    else:
        encoded = length.to_bytes((length.bit_length() + 7) // 8, 'big')
        head = bytes([0x80 | len(encoded)]) + encoded
    return bytes([tag]) + head + content


def der_oid(dotted):
    arcs = [int(arc) for arc in dotted.split('.')]
    body = bytearray()
    for value in [arcs[0] * 40 + arcs[1]] + arcs[2:]:
        chunk = [value & 0x7F]
        value >>= 7
        while value:
            chunk.append(0x80 | (value & 0x7F))
            value >>= 7
        body += bytes(reversed(chunk))
    return der_tlv(0x06, bytes(body))


def der_name(common_name):
    """A Name with one commonName. bytes are taken as the AttributeValue itself, for refused vectors."""
    value = common_name if isinstance(common_name, bytes) else der_tlv(0x0C, common_name.encode('utf-8'))
    attribute = der_tlv(0x30, der_oid('2.5.4.3') + value)
    return der_tlv(0x30, der_tlv(0x31, attribute))


def nested_to_fit(build, limit):
    """The largest build(value) no longer than limit, where value is NULL nested in SEQUENCEs as deep as fits."""
    base = len(build(der_tlv(0x05, b'')))
    nested = der_tlv(0x05, b'')
    while base + len(der_tlv(0x30, nested)) - 2 + 16 <= limit:
        nested = der_tlv(0x30, nested)
    built = build(nested)
    while len(built) > limit:
        count = nested[1] & 0x7F if nested[1] & 0x80 else 0
        nested = nested[2 + count:]
        built = build(nested)
    return built


def der_time(unix_seconds):
    moment = datetime.datetime.fromtimestamp(unix_seconds, datetime.timezone.utc)
    assert 1950 <= moment.year < 2050
    return der_tlv(0x17, moment.strftime('%y%m%d%H%M%SZ').encode('ascii'))


def der_extension(oid, critical, value):
    return der_tlv(0x30, der_oid(oid) + (b'\x01\x01\xff' if critical else b'') + der_tlv(0x04, value))


ECDSA_WITH_SHA256 = der_tlv(0x30, der_oid('1.2.840.10045.4.3.2'))
BASIC_CONSTRAINTS_OID, KEY_USAGE_OID = '2.5.29.19', '2.5.29.15'
END_ENTITY = der_extension(BASIC_CONSTRAINTS_OID, True, b'\x30\x00')
CERTIFICATE_AUTHORITY = der_extension(BASIC_CONSTRAINTS_OID, True, b'\x30\x03\x01\x01\xff')
DIGITAL_SIGNATURE = der_extension(KEY_USAGE_OID, True, b'\x03\x02\x07\x80')


def refused_vector(name, content, envelope, code, certificate_code=None):
    """One refused vector; a CertificateRefused one must name its certificate code, and only it may."""
    if (code == 'CertificateRefused') != (certificate_code is not None):
        raise ValueError(f'{name}: a CertificateRefused vector, and only one, names its certificate code')
    vector = {'name': name, 'contentBase64': b64(content), 'envelopeBase64': b64(envelope), 'refusal': code}
    if certificate_code is not None:
        vector['certificateCode'] = certificate_code
    return vector


def certificate(label, issuer, subject, not_before, not_after, subject_key, extensions, signer, tbs_algorithm=ECDSA_WITH_SHA256):
    """A DER X.509 v3 certificate, ECDSA with SHA-256, signed with a low S as every signature here is. tbs_algorithm
    replaces tbsCertificate.signature only (the outer signatureAlgorithm stays the pin), for refused vectors."""
    serial = int.from_bytes(hashlib.sha256(('bam-wire test serial: ' + label).encode()).digest()[:16], 'big') >> 1
    tbs = der_tlv(0x30,
                  der_tlv(0xA0, der_integer(2))
                  + der_integer(serial)
                  + tbs_algorithm
                  + der_name(issuer)
                  + der_tlv(0x30, der_time(not_before) + der_time(not_after))
                  + der_name(subject)
                  + subject_key.spki
                  + der_tlv(0xA3, der_tlv(0x30, b''.join(extensions))))
    r, s = low_s_sign(signer.d, tbs)
    return der_tlv(0x30, tbs + ECDSA_WITH_SHA256 + der_tlv(0x03, b'\x00' + der(r, s)))


def content_payload_text(account, media_type, length, sha256_hex, signed):
    return '\n'.join([CONTENT_TAG, 'account:' + account, 'type:' + media_type, 'length:' + str(length),
                      'sha256:' + sha256_hex, 'signed:' + str(signed)])


def content_envelope(parts, kind=1):
    return CONTENT_MAGIC + bytes([kind]) + b''.join(len(part).to_bytes(4, 'big') + part for part in parts)


def content_signature(context):
    account, device, request, entry = context['account'], context['device'], context['request'], context['entry']
    chain_ref = der_extension(three_headz_oid(CERTIFICATE_EXTENSIONS_ARC, CHAIN_REF_ARC), True,
                              context['chain_ref_der'](account, entry['seq'], entry['hash']))
    process = account_key('content process key')
    stranger = account_key('content stranger key')
    device_from, device_to = 1764547200, 1827619200            # 2025-12-01 to 2027-12-01
    issued = 1765584000                                        # 2025-12-13T00:00:00Z
    signed = issued + 3600
    device_name = 'SKIP device ' + device.fingerprint()[:16]
    request_name = 'SKIP request ' + request.fingerprint()[:16]
    process_name = 'SKIP process ' + process.fingerprint()[:16]
    device_certificate = certificate('content device', device_name, device_name, device_from, device_to, device, [chain_ref], device)

    def process_certificate_with(label, extensions, signer=request, not_after=issued + 12 * 3600, issuer=request_name,
                                 tbs_algorithm=ECDSA_WITH_SHA256):
        return certificate(label, issuer, process_name, issued, not_after, process, extensions, signer, tbs_algorithm)

    process_certificate = process_certificate_with('content process', [END_ENTITY, DIGITAL_SIGNATURE, chain_ref])

    def payload_for(content, media_type, signed_at=signed):
        return content_payload_text(account, media_type, len(content), hashlib.sha256(content).hexdigest(), signed_at).encode('utf-8')

    def envelope_for(payload, signature, receipts=()):
        return content_envelope([payload, signature, process_certificate, device_certificate] + list(receipts))

    def signed_envelope(content, media_type):
        payload = payload_for(content, media_type)
        signature = der(*low_s_sign(process.d, payload))
        return payload, signature, envelope_for(payload, signature)

    def expect(content, media_type):
        return {'accountId': account, 'type': media_type, 'length': len(content), 'sha256': hashlib.sha256(content).hexdigest(),
                'signed': signed, 'referenceTime': signed, 'timeSource': 'Signer'}

    text = 'Hello from Ada. Café ☕\nSecond line, posted as typed.'.encode('utf-8')
    image = b'\x89PNG\r\n\x1a\n' + b''.join(hashlib.sha256(b'content image ' + bytes([i])).digest() for i in range(8))
    valid_inputs = [
        ('a UTF-8 text post', text, 'text/plain'),
        ('an image file, signed as its bytes', image, 'image/png'),
        ('empty content: length 0 is written 0', b'', 'text/plain'),
        ('a media type using the listed punctuation', b'{"post":"hello"}', 'application/vnd.bam+json'),
    ]
    valid = []
    for name, content, media_type in valid_inputs:
        payload, signature, envelope = signed_envelope(content, media_type)
        valid.append({'name': name, 'contentBase64': b64(content), 'payloadText': payload.decode('utf-8'),
                      'signatureHex': signature.hex(), 'envelopeBase64': b64(envelope), 'expect': expect(content, media_type)})

    text_payload, text_signature, text_envelope = signed_envelope(text, 'text/plain')
    r, s = low_s_sign(process.d, text_payload)
    other_payload = payload_for(b'Some other post.', 'text/plain')
    stranger_signature = der(*low_s_sign(stranger.d, text_payload))
    padded_r = b'\x02' + bytes([len(der_integer(r)) - 1]) + b'\x00' + der_integer(r)[2:]
    non_strict = b'\x30' + bytes([len(padded_r) + len(der_integer(s))]) + padded_r + der_integer(s)
    refused = [
        ('a byte of the content changed', text[:-1] + bytes([text[-1] ^ 1]), text_envelope, 'ContentMismatch'),
        ('a byte appended to the content', text + b'\n', text_envelope, 'ContentMismatch'),
        ('the content of another signed post', b'Some other post.', text_envelope, 'ContentMismatch'),
        ('the same signature with a high S', text, envelope_for(text_payload, der(r, N - s)), 'NonCanonicalSignature'),
        ('the same signature with a needless leading zero on r', text, envelope_for(text_payload, non_strict), 'NonCanonicalSignature'),
        ('a signature by a key the process certificate does not name', text, envelope_for(text_payload, stranger_signature), 'BadSignature'),
        ('a signature over another payload', text, envelope_for(text_payload, der(*low_s_sign(process.d, other_payload))), 'BadSignature'),
        ('a malformed payload is refused before the content is compared', text,
         envelope_for(text_payload + b'\n', der(*low_s_sign(process.d, text_payload + b'\n'))), 'MalformedPayload'),
    ]

    # Parts 3 and 4 are each exactly one DER certificate, byte for byte, and the process certificate's chainRef names the
    # payload's account (bam.protocol#190 review). Each case keeps a valid signature over the text payload by the process
    # key, so only the part named is wrong.
    def with_parts(process_part, device_part=device_certificate):
        return content_envelope([text_payload, text_signature, process_part, device_part])

    def pem(der_bytes):
        body = base64.b64encode(der_bytes).decode('ascii')
        lines = [body[i:i + 64] for i in range(0, len(body), 64)]
        return ('-----BEGIN CERTIFICATE-----\n' + '\n'.join(lines) + '\n-----END CERTIFICATE-----\n').encode('ascii')

    class SpkiOnly:
        def __init__(self, spki):
            self.spki = spki

    nested = der_tlv(0x05, b'')
    while len(der_tlv(0x30, nested)) <= CONTENT_PART_MAX:
        nested = der_tlv(0x30, nested)
    pkcs7 = der_tlv(0x30, der_oid('1.2.840.113549.1.7.2') + der_tlv(0xA0, der_tlv(0x30,
        der_integer(1) + der_tlv(0x31, b'') + der_tlv(0x30, der_oid('1.2.840.113549.1.7.1'))
        + der_tlv(0xA0, device_certificate + process_certificate) + der_tlv(0x31, b''))))
    rsa_modulus = int.from_bytes(b''.join(hashlib.sha256(b'content rsa key ' + bytes([i])).digest() for i in range(8)), 'big') | (1 << 2047) | 1
    rsa_spki = der_tlv(0x30, der_tlv(0x30, der_oid('1.2.840.113549.1.1.1') + b'\x05\x00')
                       + der_tlv(0x03, b'\x00' + der_tlv(0x30, der_tlv(0x02, b'\x00' + rsa_modulus.to_bytes(256, 'big')) + der_integer(65537))))

    def process_certificate_keyed(label, spki):
        return certificate(label, request_name, process_name, issued, issued + 12 * 3600, SpkiOnly(spki), [END_ENTITY, DIGITAL_SIGNATURE, chain_ref], request)

    def long_form(element):
        # The same element with its length written one byte longer than DER allows (a leading zero length byte).
        assert element[1] & 0x80, 'expects a long-form length already'
        count = element[1] & 0x7F
        return bytes([element[0], 0x80 | (count + 1), 0]) + element[2:]

    def outer_content(certificate_der):
        count = certificate_der[1] & 0x7F
        return certificate_der[2 + count:]

    def tbs_long_form(certificate_der):
        content = outer_content(certificate_der)
        tbs_count = content[1] & 0x7F
        tbs_length = int.from_bytes(content[2:2 + tbs_count], 'big')
        tbs = content[:2 + tbs_count + tbs_length]
        return der_tlv(0x30, long_form(tbs) + content[len(tbs):])

    def with_outer_algorithm(certificate_der, algorithm):
        # The same certificate with its outer signatureAlgorithm replaced; tbsCertificate.signature is untouched.
        content = outer_content(certificate_der)
        tbs_count = content[1] & 0x7F
        tbs = content[:2 + tbs_count + int.from_bytes(content[2:2 + tbs_count], 'big')]
        rest = content[len(tbs):]
        assert rest.startswith(ECDSA_WITH_SHA256)
        return der_tlv(0x30, tbs + algorithm + rest[len(ECDSA_WITH_SHA256):])

    null_parameters = der_tlv(0x30, der_oid('1.2.840.10045.4.3.2') + b'\x05\x00')
    ber_parameters = der_tlv(0x30, der_oid('1.2.840.10045.4.3.2') + b'\x05\x81\x00')
    sha384_algorithm = der_tlv(0x30, der_oid('1.2.840.10045.4.3.3'))

    def indefinite(certificate_der):
        return b'\x30\x80' + outer_content(certificate_der) + b'\x00\x00'

    other_account = hashlib.sha256(b'content other account').hexdigest()
    other_chain_ref = der_extension(three_headz_oid(CERTIFICATE_EXTENSIONS_ARC, CHAIN_REF_ARC), True,
                                    context['chain_ref_der'](other_account, entry['seq'], entry['hash']))
    refused += [
        ('a process certificate nested in SEQUENCEs to the part limit', text, with_parts(nested), 'BadSignature'),
        ('the process certificate with a byte after it', text, with_parts(process_certificate + b'\x00'), 'BadSignature'),
        ('the process certificate in PEM', text, with_parts(pem(process_certificate)), 'BadSignature'),
        ('a certificates-only PKCS#7 bundle of the device and process certificates', text, with_parts(pkcs7), 'BadSignature'),
        ('a process key with explicit curve parameters', text,
         with_parts(process_certificate_keyed('content process explicit', SPKI_EXPLICIT + process.point)), 'BadSignature'),
        ('an RSA process key', text, with_parts(process_certificate_keyed('content process rsa', rsa_spki)), 'BadSignature'),
        ('a process certificate whose chainRef names another account', text,
         with_parts(process_certificate_with('content process other account', [END_ENTITY, DIGITAL_SIGNATURE, other_chain_ref])), 'AccountMismatch'),
        ('a process certificate with no chainRef', text,
         with_parts(process_certificate_with('content process no chainRef', [END_ENTITY, DIGITAL_SIGNATURE])), 'AccountMismatch'),
        ('the process certificate with a non-minimal outer length', text, with_parts(long_form(process_certificate)), 'BadSignature'),
        ('the process certificate with a non-minimal tbsCertificate length', text, with_parts(tbs_long_form(process_certificate)), 'BadSignature'),
        ('the process certificate with an indefinite outer length', text, with_parts(indefinite(process_certificate)), 'BadSignature'),
        ('the process certificate with NULL signature algorithm parameters', text, with_parts(with_outer_algorithm(process_certificate, null_parameters)), 'BadSignature'),
        ('the process certificate with BER inside the signature algorithm parameters', text, with_parts(with_outer_algorithm(process_certificate, ber_parameters)), 'BadSignature'),
        ('the process certificate with an outer algorithm that is not its tbsCertificate algorithm', text, with_parts(with_outer_algorithm(process_certificate, sha384_algorithm)), 'BadSignature'),
        ('the process certificate signed over a tbsCertificate whose algorithm has NULL parameters', text,
         with_parts(process_certificate_with('content process', [END_ENTITY, DIGITAL_SIGNATURE, chain_ref], tbs_algorithm=null_parameters)), 'BadSignature'),
        ('the device certificate signed over a tbsCertificate whose algorithm has NULL parameters', text,
         with_parts(process_certificate, certificate('content device', device_name, device_name, device_from, device_to, device, [chain_ref], device,
                                                     null_parameters)), 'CertificateRefused', 'MalformedCertificate'),
        ('the device certificate with NULL signature algorithm parameters', text, with_parts(process_certificate, with_outer_algorithm(device_certificate, null_parameters)), 'CertificateRefused', 'MalformedCertificate'),
        ('the device certificate with BER inside the signature algorithm parameters', text, with_parts(process_certificate, with_outer_algorithm(device_certificate, ber_parameters)), 'CertificateRefused', 'MalformedCertificate'),
        ('the device certificate with a non-minimal outer length', text, with_parts(process_certificate, long_form(device_certificate)), 'CertificateRefused', 'MalformedCertificate'),
        ('the device certificate with an indefinite outer length', text, with_parts(process_certificate, indefinite(device_certificate)), 'CertificateRefused', 'MalformedCertificate'),
        ('the device certificate with a byte after it', text, with_parts(process_certificate, device_certificate + b'\x00'), 'CertificateRefused', 'MalformedCertificate'),
        ('the device certificate in PEM', text, with_parts(process_certificate, pem(device_certificate)), 'CertificateRefused', 'MalformedCertificate'),
    ]

    sha = hashlib.sha256(text).hexdigest()

    def lines_payload(lines):
        return '\n'.join([CONTENT_TAG] + lines).encode('utf-8')

    good_lines = ['account:' + account, 'type:text/plain', 'length:' + str(len(text)), 'sha256:' + sha, 'signed:' + str(signed)]

    def replaced(index, line):
        return lines_payload(good_lines[:index] + [line] + good_lines[index + 1:])

    malformed_payloads = [
        ('a trailing line feed', lines_payload(good_lines) + b'\n'),
        ('CRLF line endings', lines_payload(good_lines).replace(b'\n', b'\r\n')),
        ('a byte order mark before the tag', b'\xef\xbb\xbf' + lines_payload(good_lines)),
        ('an unknown version tag', lines_payload(good_lines).replace(b'BAM-CONTENT-1', b'BAM-CONTENT-2')),
        ('a field missing', lines_payload(good_lines[:4])),
        ('two fields swapped', lines_payload([good_lines[1], good_lines[0]] + good_lines[2:])),
        ('a field repeated', lines_payload(good_lines[:3] + [good_lines[2]] + good_lines[3:])),
        ('an unknown field', lines_payload(good_lines + ['note:hello'])),
        ('a space after the colon', replaced(2, 'length: ' + str(len(text)))),
        ('a 63-digit account id', replaced(0, 'account:' + account[:63])),
        ('an account id in uppercase hex', replaced(0, 'account:' + account.upper())),
        ('a sha256 in uppercase hex', replaced(3, 'sha256:' + sha.upper())),
        ('a length with a leading zero', replaced(2, 'length:0' + str(len(text)))),
        ('a length with a sign', replaced(2, 'length:+' + str(len(text)))),
        ('a length of 2^53', replaced(2, 'length:' + str(1 << 53))),
        ('a negative signing time', replaced(4, 'signed:-1')),
        ('a media type in uppercase', replaced(1, 'type:Text/plain')),
        ('a media type with a parameter', replaced(1, 'type:text/plain;charset=utf-8')),
        ('a media type with two slashes', replaced(1, 'type:text/plain/x')),
        ('a media type with no slash', replaced(1, 'type:textplain')),
        ('a media type with an empty subtype', replaced(1, 'type:abc/')),
        ('a media type whose subtype starts with punctuation', replaced(1, 'type:text/.plain')),
        ('a media type of 128 bytes', replaced(1, 'type:application/' + 'x' * 116)),
        ('a byte that is not UTF-8', replaced(1, 'type:text/plain').replace(b'type:text/plain', b'type:text/pl\xffin')),
    ]
    assert len(('application/' + 'x' * 116).encode()) == 128

    def framed(parts, kind=1, magic=CONTENT_MAGIC):
        return magic + bytes([kind]) + b''.join(len(part).to_bytes(4, 'big') + part for part in parts)

    good_parts = [text_payload, text_signature, process_certificate, device_certificate]
    malformed_envelopes = [
        ('the wrong magic', framed(good_parts, magic=b'BAMCSE2')),
        ('kind 0', framed(good_parts, kind=0)),
        ('kind 2, which version 1 does not define', framed(good_parts, kind=2)),
        ('the magic alone', CONTENT_MAGIC),
        ('a part cut short', framed(good_parts)[:-1]),
        ('three parts', framed(good_parts[:3])),
        ('an empty part', framed([text_payload, b'', process_certificate, device_certificate])),
        ('an empty receipt', framed(good_parts + [b''])),
        ('nine receipts, one more than eight', framed(good_parts + [b'r'] * 9)),
        ('a byte after the last part', framed(good_parts) + b'\x00'),
        ('a part declared 65 537 bytes long', CONTENT_MAGIC + b'\x01' + (CONTENT_PART_MAX + 1).to_bytes(4, 'big') + b'\x00' * 16),
    ]
    eight_receipts = framed(good_parts + [b'receipt ' + bytes([0x30 + i]) for i in range(8)])

    # Inline: the envelope's base64url must leave a partial final group, so the padding and final-bit cases exist.
    inline_content = text
    inline_envelope = text_envelope
    encoded = b64url(inline_envelope)
    assert len(inline_envelope) % 3 != 0, len(inline_envelope) % 3
    last = encoded[-1]
    alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_'
    unused_bits = 4 if len(inline_envelope) % 3 == 1 else 2
    nonzero_final = encoded[:-1] + alphabet[alphabet.index(last) | 1]
    assert alphabet.index(last) & ((1 << unused_bits) - 1) == 0
    post = inline_content.decode('utf-8') + '\n' + INLINE_PREFIX
    # Signed over a post whose first line also starts with the prefix: only the last line is the signature.
    earlier_content = b'bam-signature: is how I sign.\n' + inline_content
    earlier_envelope = signed_envelope(earlier_content, 'text/plain')[2]
    inline = [
        ('a signed post', post + encoded, 'Signed'),
        ('a carriage return after the signature', post + encoded + '\r', 'Signed'),
        ('spaces and a tab after the signature', post + encoded + ' \t ', 'Signed'),
        ('an earlier line that starts with the prefix is part of the post', earlier_content.decode('utf-8') + '\n' + INLINE_PREFIX + b64url(earlier_envelope), 'Signed'),
        ('a last line in another case', inline_content.decode('utf-8') + '\nBam-signature:' + encoded, 'None'),
        ('a space before the prefix', inline_content.decode('utf-8') + '\n bam-signature:' + encoded, 'None'),
        ('a space before the colon', inline_content.decode('utf-8') + '\nbam-signature :' + encoded, 'None'),
        ('the prefix on the only line, with no line feed before it', INLINE_PREFIX + encoded, 'None'),
        ('padding', post + encoded + '=' * (4 - len(encoded) % 4), 'MalformedEnvelope'),
        ('a space inside the base64url', post + encoded[:20] + ' ' + encoded[20:], 'MalformedEnvelope'),
        ('a space between the prefix and the base64url', post + ' ' + encoded, 'MalformedEnvelope'),
        ('standard base64 characters', post + encoded.replace('-', '+').replace('_', '/') + ('' if ('-' in encoded or '_' in encoded) else '+'), 'MalformedEnvelope'),
        ('unused bits set in the final character', post + nonzero_final, 'MalformedEnvelope'),
        ('nothing after the prefix', post, 'MalformedEnvelope'),
        ('a base64url that decodes to something other than an envelope', post + b64url(b'not an envelope'), 'MalformedEnvelope'),
    ]

    def inline_vector(name, text_value, result):
        vector = {'name': name, 'postText': text_value, 'result': result}
        if result == 'Signed':
            vector['contentBase64'] = b64(text_value[:text_value.rindex('\n')].encode('utf-8'))
            vector['envelopeBase64'] = b64(earlier_envelope if text_value.startswith('bam-signature:') else inline_envelope)
        return vector

    certificate_cases = [
        ('a certificate authority', process_certificate_with('content process ca', [CERTIFICATE_AUTHORITY, DIGITAL_SIGNATURE, chain_ref])),
        ('valid for 24 hours and one second', process_certificate_with('content process long', [END_ENTITY, DIGITAL_SIGNATURE, chain_ref], not_after=issued + 86401)),
        ('no chainRef', process_certificate_with('content process unanchored', [END_ENTITY, DIGITAL_SIGNATURE])),
        ('chainRef not critical', process_certificate_with('content process lax', [END_ENTITY, DIGITAL_SIGNATURE,
                                                                                     der_extension(three_headz_oid(CERTIFICATE_EXTENSIONS_ARC, CHAIN_REF_ARC), False, context['chain_ref_der'](account, entry['seq'], entry['hash']))])),
        ('signed by the device key, not the request key', process_certificate_with('content process device-signed', [END_ENTITY, DIGITAL_SIGNATURE, chain_ref], signer=device)),
        ('an unknown critical extension', process_certificate_with('content process unknown', [END_ENTITY, DIGITAL_SIGNATURE, chain_ref, der_extension('2.5.29.17', True, der_tlv(0x30, der_tlv(0x82, b'example.test')))])),
        ('keyUsage repeated', process_certificate_with('content process repeated', [END_ENTITY, DIGITAL_SIGNATURE, DIGITAL_SIGNATURE, chain_ref])),
        ('the device certificate, offered as a process certificate', device_certificate),
    ]

    # Not a conformance vector: C# today passes this to the rules, while bam.js and bam.py refuse a constructed name value
    # at step 3. bam.protocol#202 moves DER inside tbsCertificate into the verifier, after which it is a step-3 refusal in
    # every port and joins the refused vectors (bam.protocol#200).
    nested_issuer = nested_to_fit(lambda value: process_certificate_with('content process nested issuer', [END_ENTITY, DIGITAL_SIGNATURE, chain_ref],
                                                                        issuer=value), CONTENT_PART_MAX)

    write('content-signature.json', {
        'description': 'Content signature vectors (bam.protocol#122; spec/content-signature.md). The signer is device b of '
                       'account-key-chain.json, current at its head: the device certificate is signed by its own device key, '
                       'and the process certificate by the request key listed beside it at seq 1. Both carry a critical '
                       'chainRef naming that entry. Keys are test keys as in account-key-chain.json; the process key\'s scalar '
                       'is derived the same way from its name. Signatures use RFC 6979 nonces with a low S, so this file is '
                       'regenerated byte for byte. No vector carries a BAM-RECEIPT-1 receipt yet: those arrive with '
                       'bam.protocol#103, and until then the reference time is the signer\'s.',
        'tag': CONTENT_TAG,
        'magic': CONTENT_MAGIC.decode('ascii'),
        'limits': {'partBytes': CONTENT_PART_MAX, 'receipts': CONTENT_RECEIPTS_MAX, 'envelopeBytes': CONTENT_ENVELOPE_MAX},
        'signer': {
            'accountId': account,
            'chain': 'account-key-chain.json',
            'chainSeq': entry['seq'],
            'chainEnvelopeHash': entry['hash'],
            'deviceKeyFingerprint': device.fingerprint(),
            'requestKeyFingerprint': request.fingerprint(),
            'processKey': {'name': process.name, 'privateScalarHex': b32(process.d).hex(), 'spkiBase64Url': b64url(process.spki),
                           'fingerprint': process.fingerprint()},
            'strangerKeyFingerprint': stranger.fingerprint(),
            'deviceCertificateBase64': b64(device_certificate),
            'processCertificateBase64': b64(process_certificate),
            'processNotBefore': issued,
            'processNotAfter': issued + 12 * 3600,
        },
        'valid': valid,
        'eightReceipts': {'note': 'Eight receipt parts, the most an envelope carries; they are not real receipts, so only the '
                                  'envelope decodes. The signature and content are those of the first valid vector.',
                          'envelopeBase64': b64(eight_receipts), 'receiptCount': 8},
        # A CertificateRefused vector names its certificate code in its own tuple (refused_vector refuses one that doesn't),
        # so a later vector refused by the rules with another code can't be mislabelled.
        'refused': [refused_vector(*vector) for vector in refused],
        'malformedPayloads': [{'name': name, 'payloadBase64': b64(data)} for name, data in malformed_payloads],
        'malformedEnvelopes': [{'name': name, 'envelopeBase64': b64(data), 'refusal': 'MalformedEnvelope'} for name, data in malformed_envelopes],
        'inline': [inline_vector(name, text_value, result) for name, text_value, result in inline],
        'processCertificatesRefused': {
            'note': 'Process certificates for the certificate rules (socialkeyinfrastructure.io#77, '
                    'spec/account-key-chain.md "chainRef"): each differs from signer.processCertificateBase64 in the one way '
                    'named (the last is the device certificate itself, in the process certificate\'s place), and a verifier refuses each. '
                    'Their refusal codes are the certificate verifier\'s.',
            'certificates': [{'name': name, 'certificateBase64': b64(data)} for name, data in certificate_cases],
        },
        'csharpOnly': {
            'note': 'Not conformance vectors; ports ignore this section. bam.protocol.tests uses them to pin what the C# verifier does '
                    'today. nestedIssuerProcessCertificate is signer.processCertificateBase64 with its issuer AttributeValue nested in '
                    'SEQUENCEs to the 65 536-byte part limit: C# passes it to the certificate rules intact without recursing, until '
                    'bam.protocol#202 makes DER inside tbsCertificate the verifier\'s and it is refused at step 3 like the ports do.',
            'nestedIssuerProcessCertificateBase64': b64(nested_issuer),
        },
    })


if __name__ == '__main__':
    assert multiply(N, G) is None
    assert len(SPKI_EXPLICIT) == 0x14F - 65
    keys()
    canonical_request()
    signatures()
    der_raw()
    tokens()
    request_proofs()
    request_proofs_v2()
    messages()
    content_signature(account_key_chain())
    account_key_chain_passkeys()
    account_key_chain_push()
    import sealed
    sealed.write_all()
    import clients
    clients.write_all()
