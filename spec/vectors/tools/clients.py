"""Writes the service-client vectors: service-description.json and client-statement.json.

They pin `bam-service-description/1` (bam.protocol#240) and `BAM-CLIENT-STATEMENT-1` (bam.protocol#237) from the
generated-service-clients design (threeheadz-tracker#63, revision 5) ahead of the C# implementation, so bam.js#35 and
bam.py#7 can be built against them. Where the design is silent, these files pin a choice; ../README.md lists each one.

Run through generate.py, which calls write_all(). Standard library only and deterministic, like the rest: the keys are
derived from labels, the signatures use RFC 6979, and no clock is read. The statement checks below are a second,
independent reading of the design's six client checks: every vector's expected outcome is asserted against them before
anything is written.
"""
import base64
import hashlib
import json

import generate as g

DESCRIPTION_FORMAT = 'bam-service-description/1'
WIRE_FORMAT = 'bam-wire/1'
STATEMENT_TAG = 'BAM-CLIENT-STATEMENT-1'
AUDIENCE = 'https://api.example.test'
SERVICE = 'SampleService'
ASSEMBLY = 'Bam.Sample'
NOW = 1790000000
FUTURE_LIMIT = 300

TEST_KEY_NOTE = ('TEST KEY, for these vectors only. Derived from a fixed label like every key in keys.json; it is public, '
                 'so never use it to sign anything real.')
HOST = g.Key('client-statement host', 'The host key (the token-signing key) that signs client statements. ' + TEST_KEY_NOTE)
HOST_NEXT = g.Key('client-statement host next', 'The host key after a planned change: published as `next`, then made '
                  '`current`. ' + TEST_KEY_NOTE)
STRANGER = g.Key('client-statement stranger', 'A key no client pins. Its signatures must be refused. ' + TEST_KEY_NOTE)


# --- bam-service-description/1 ------------------------------------------------------------------

def primitive(name, nullable=False):
    return {'kind': 'primitive', 'type': name, 'nullable': nullable}


def named(kind, name, nullable=False):
    return {'kind': kind, 'type': name, 'nullable': nullable}


def array(element, nullable=False):
    return {'kind': 'array', 'nullable': nullable, 'element': element}


def dictionary(value, nullable=False):
    return {'kind': 'map', 'nullable': nullable, 'value': value}


def member(name, type_reference):
    return {'name': name, 'type': type_reference}


def operation(method, access, proof, parameters, returns):
    return {
        'name': method,
        'operationIdentifier': 'Bam.Sample.%s+%s, %s' % (SERVICE, method, ASSEMBLY),
        'access': access,
        'proof': proof,
        'parameters': parameters,
        'returns': returns,
    }


TYPES = [
    {'name': 'Address', 'kind': 'object', 'members': [
        member('line1', primitive('string')),
        member('line2', primitive('string', nullable=True)),
        member('city', primitive('string')),
        member('postalCode', primitive('string')),
    ]},
    {'name': 'Order', 'kind': 'object', 'members': [
        member('id', primitive('string')),
        member('number', primitive('long')),
        member('ledgerKey', primitive('uint128')),
        member('status', named('enum', 'OrderStatus')),
        member('flags', named('flags', 'OrderFlags')),
        member('shipTo', named('object', 'Address')),
        member('billTo', named('object', 'Address', nullable=True)),
        member('lines', array(named('object', 'OrderLine'))),
        member('placedAt', primitive('dateTimeOffset')),
        member('shippedAt', primitive('dateTimeOffset', nullable=True)),
        member('tags', dictionary(primitive('string'))),
        member('note', primitive('string', nullable=True)),
    ]},
    {'name': 'OrderFlags', 'kind': 'flags', 'values': ['Gift', 'Express']},
    {'name': 'OrderLine', 'kind': 'object', 'members': [
        member('sku', primitive('string')),
        member('quantity', primitive('int')),
        member('unitPrice', primitive('decimal')),
    ]},
    {'name': 'OrderStatus', 'kind': 'enum', 'values': ['Pending', 'Shipped', 'Cancelled']},
]


def operations(proof_read, proof_execute, with_write):
    found = [
        operation('Echo', 'Read', proof_read, [member('message', primitive('string'))], primitive('string')),
        operation('GetOrder', 'Read', proof_read, [member('number', primitive('long'))],
                  named('object', 'Order', nullable=True)),
        operation('ListOrders', 'Read', proof_read, [member('status', named('enum', 'OrderStatus', nullable=True)),
                                                     member('limit', primitive('int'))],
                  array(named('object', 'Order'))),
        operation('MarkShipped', 'Execute', proof_execute, [member('number', primitive('long'))], None),
        operation('PlaceOrder', 'Execute', proof_execute, [member('shipTo', named('object', 'Address')),
                                                           member('lines', array(named('object', 'OrderLine'))),
                                                           member('flags', named('flags', 'OrderFlags')),
                                                           member('note', primitive('string', nullable=True))],
                  named('object', 'Order')),
    ]
    if with_write:
        found.append(operation('CancelOrder', 'Write', 'required', [member('number', primitive('long'))], None))
    return found


def description(operations_list, proof_required_at_or_above=None, kind='web', transports=None, format_=DESCRIPTION_FORMAT,
                wire_format=WIRE_FORMAT, name=SERVICE, types=None):
    # Member order is the design's New Types row for ServiceDescription. A host adds proofRequiredAtOrAbove; a
    # description built from an assembly has none.
    document = {
        'name': name,
        'kind': kind,
        'transports': ['http'] if transports is None else transports,
        'operations': sorted(operations_list, key=lambda entry: entry['name']),
        'types': TYPES if types is None else types,
        'format': format_,
        'wireFormat': wire_format,
    }
    if proof_required_at_or_above is not None:
        document['proofRequiredAtOrAbove'] = proof_required_at_or_above
    return document


def body_of(document):
    """The bytes a host serves: compact JSON (Newtonsoft's Formatting.None), UTF-8, no byte-order mark."""
    return json.dumps(document, separators=(',', ':'), ensure_ascii=False).encode('utf-8')


def sha256_hex(data):
    return hashlib.sha256(data).hexdigest()


def served():
    """The Execute list a host serves: Read and Execute operations, proofs resolved with its threshold (Execute)."""
    return description(operations('not-required', 'required', with_write=False), proof_required_at_or_above='Execute')


def from_assembly():
    """What `bam gen` builds from the assembly: every described operation, proofs only from [RequireRequestProof]."""
    return description(operations('unspecified', 'unspecified', with_write=True))


def previous():
    """An older build of the served list, without PlaceOrder: a validly signed body that is not the current one."""
    document = served()
    document['operations'] = [entry for entry in document['operations'] if entry['name'] != 'PlaceOrder']
    return document


def document_entry(name, why, document):
    body = body_of(document)
    return {
        'name': name,
        'why': why,
        'description': document,
        'bodyBase64': g.b64(body),
        'sha256': sha256_hex(body),
    }


# --- BAM-CLIENT-STATEMENT-1 ---------------------------------------------------------------------

def statement_text(audience, service, language, list_name, body_sha256, description_sha256, signed_at,
                   tag=STATEMENT_TAG):
    return '\n'.join([tag, audience, service, language, list_name, body_sha256, description_sha256, str(signed_at)])


def header_value(text, signer, signature=None):
    encoded = text.encode('utf-8')
    if signature is None:
        signature = g.der(*g.sign(signer.d, encoded))
    return g.b64url(encoded) + '.' + g.b64url(signature)


def b64url_decode(text):
    if not text or any(c not in 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_' for c in text):
        raise ValueError('not base64url')
    if len(text) % 4 == 1:
        raise ValueError('not base64url')
    return base64.urlsafe_b64decode(text + '=' * (-len(text) % 4))


def parse_der(signature):
    def integer(data, at):
        if data[at] != 0x02 or data[at + 1] > 33:
            raise ValueError('not DER')
        length = data[at + 1]
        value = data[at + 2:at + 2 + length]
        if len(value) != length or length == 0 or (value[0] & 0x80) or (length > 1 and value[0] == 0 and not value[1] & 0x80):
            raise ValueError('not DER')
        return int.from_bytes(value, 'big'), at + 2 + length

    if len(signature) < 8 or signature[0] != 0x30 or signature[1] != len(signature) - 2:
        raise ValueError('not DER')
    r, at = integer(signature, 2)
    s, at = integer(signature, at)
    if at != len(signature):
        raise ValueError('not DER')
    return r, s


def verifies(key, message, signature):
    try:
        r, s = parse_der(signature)
    except (ValueError, IndexError):
        return False
    if not (1 <= r < g.N and 1 <= s < g.N):
        return False
    z = int.from_bytes(hashlib.sha256(message).digest(), 'big')
    w = pow(s, -1, g.N)
    point = g.add(g.multiply(z * w % g.N, g.G), g.multiply(r * w % g.N, (key.x, key.y)))
    return point is not None and point[0] % g.N == r


BODIES = {}
PINS = {key.fingerprint(): key for key in (HOST, HOST_NEXT, STRANGER)}


def check(header, body, expected, pins, now, remembered):
    """The design's six client checks (Signing, "What a client checks"). Returns (outcome, reason, list)."""
    if header is None:
        return 'refused', 'missing-statement', None
    parts = header.split('.')
    if len(parts) != 2:
        return 'refused', 'malformed', None
    try:
        text_bytes, signature = b64url_decode(parts[0]), b64url_decode(parts[1])
    except ValueError:
        return 'refused', 'malformed', None
    # 1. The signature verifies with a pinned fingerprint's key, over the decoded statement bytes as sent.
    if not any(verifies(PINS[pin], text_bytes, signature) for pin in pins):
        return 'refused', 'signature', None
    try:
        text = text_bytes.decode('utf-8')
    except UnicodeDecodeError:
        return 'refused', 'malformed', None
    lines = text.split('\n')
    if len(lines) != 8 or any('\r' in line for line in lines):
        return 'refused', 'malformed', None
    tag, audience, service, language, list_name, body_hash, description_hash, signed_at = lines
    if tag != STATEMENT_TAG:
        return 'refused', 'version', None
    if not (signed_at == '0' or (signed_at[:1] in '123456789' and signed_at.isdigit() and signed_at.isascii())):
        return 'refused', 'malformed', None
    signed_at = int(signed_at)
    # 2. audience equals the origin the client was configured with.
    if audience != expected['audience']:
        return 'refused', 'audience', None
    # 3. service and language equal what it asked for; list only when the caller named the one it expects.
    if service != expected['service']:
        return 'refused', 'service', None
    if language != expected['language']:
        return 'refused', 'language', None
    if expected.get('list') is not None and list_name != expected['list']:
        return 'refused', 'list', None
    # 4. body sha-256 equals the hash of the bytes received (lower-case hex, compared exactly).
    if body_hash != sha256_hex(body):
        return 'refused', 'body-hash', None
    if language == 'json' and description_hash != body_hash:
        return 'refused', 'description-hash', None
    # 5. signed at is no more than five minutes ahead of the client's clock; never remembered when refused.
    if signed_at > now + FUTURE_LIMIT:
        return 'refused', 'future', None
    # 6. not older than the newest accepted for the same audience, service, language and list, unless the same body.
    key = (audience, service, language, list_name)
    if key in remembered:
        newest, newest_body = remembered[key]
        if signed_at < newest and body_hash != newest_body:
            return 'refused', 'older', None
    if key not in remembered or signed_at >= remembered[key][0]:
        remembered[key] = (signed_at, body_hash)
    # A change of list is accepted and reported with both names (bam.protocol#237): compared with the list last
    # accepted for the same audience, service and language.
    last_list = remembered.get(('last list', audience, service, language))
    remembered[('last list', audience, service, language)] = list_name
    if last_list is not None and last_list != list_name:
        return 'accepted', None, list_name, {'from': last_list, 'to': list_name}
    return 'accepted', None, list_name, None


def write_all():
    current = served()
    current_body = body_of(current)
    current_hash = sha256_hex(current_body)
    older = previous()
    older_body = body_of(older)
    older_hash = sha256_hex(older_body)

    # The served description as another serializer might write it: indented, format first, and one name written with
    # a \u escape. Parsing it gives the same object as served; re-serializing it gives other bytes, so a client that
    # hashes anything but the bytes it received refuses this good statement.
    reordered = {'format': current['format']}
    reordered.update((key, value) for key, value in current.items() if key != 'format')
    spaced_body = json.dumps(reordered, indent=2, ensure_ascii=False).replace('"name": "Echo"', '"name": "\\u0045cho"', 1)
    assert '\\u0045cho' in spaced_body
    spaced_body = (spaced_body + '\n').encode('utf-8')
    assert json.loads(spaced_body) == current and spaced_body != current_body
    spaced_entry = {'name': 'servedSpaced', 'description': current, 'why': 'The served description as other bytes: indented, format first, '
                    'a trailing newline and "\\u0045cho" for "Echo". It parses to the same object as served, and its '
                    'own hash is what its statement signs. Its description object is served\'s.', 'bodyBase64': g.b64(spaced_body),
                    'sha256': sha256_hex(spaced_body)}

    refused_descriptions = [
        ('a peer description', 'kind is "peer". Every emitter and createServiceClient refuse it (design: Peers).',
         'kind', description(current['operations'], 'Execute', kind='peer', transports=['tcp', 'udp'])),
        ('a description for another service', 'name is AdminService; the client asked for SampleService. The '
         'statement names SampleService, so only the description check refuses it.', 'name',
         description(current['operations'], 'Execute', name='AdminService')),
        ('an unknown description format', 'format is not bam-service-description/1.', 'format',
         description(current['operations'], 'Execute', format_='bam-service-description/2')),
        ('an unknown wire format', 'wireFormat is not bam-wire/1, the only value format a generated client speaks.',
         'wire-format', description(current['operations'], 'Execute', wire_format='bam-wire/2')),
        ('an operation id naming another method', 'The Echo operation\'s id names GetOrder (design: Deferred to the '
         'stories, bam.js#35 and bam.py#7).', 'operation-identifier',
         description([dict(current['operations'][0], operationIdentifier='Bam.Sample.SampleService+GetOrder, Bam.Sample')]
                     + current['operations'][1:], 'Execute')),
        ('an operation id naming another service', 'The Echo operation\'s id names AdminService.', 'operation-identifier',
         description([dict(current['operations'][0], operationIdentifier='Bam.Sample.AdminService+Echo, Bam.Sample')]
                     + current['operations'][1:], 'Execute')),
        ('an operation named __proto__', 'bam.js refuses names such as then, constructor and __proto__ (design: '
         'Deferred to the stories); bam.py refuses it too, as it refuses any leading underscore.', 'identifier',
         description(current['operations'] + [dict(current['operations'][0], name='__proto__',
                                                    operationIdentifier='Bam.Sample.SampleService+__proto__, Bam.Sample')],
                     'Execute')),
    ]
    refused_descriptions += [
        ('an operation named then', 'An object with a then method is treated as a promise when awaited, so bam.js '
         'refuses it (design: Deferred to the stories).', 'identifier',
         description(current['operations'] + [dict(current['operations'][0], name='then',
                                                    operationIdentifier='Bam.Sample.SampleService+then, Bam.Sample')],
                     'Execute')),
        ('an operation named constructor', 'bam.js refuses it (design: Deferred to the stories).', 'identifier',
         description(current['operations'] + [dict(current['operations'][0], name='constructor',
                                                    operationIdentifier='Bam.Sample.SampleService+constructor, Bam.Sample')],
                     'Execute')),
    ]
    refused_entries = []
    for name, why, reason, document in refused_descriptions:
        entry = document_entry(name, why, document)
        # The object is left out to keep the file small; each differs from "served" only as why says.
        del entry['description']
        entry['reason'] = reason
        # Who must refuse it. then and constructor are bam.js's only; __proto__ is also refused by bam.py, which refuses
        # any name with a leading underscore. A language not listed may still refuse under its own identifier rule.
        if reason != 'identifier':
            entry['languages'] = ['cs', 'js', 'py']
        else:
            entry['languages'] = ['js', 'py'] if name.endswith('__proto__') else ['js']
        body = body_of(document)
        # Signed like a good one, so only the description check refuses it, never the statement.
        entry['statement'] = header_value(statement_text(AUDIENCE, SERVICE, 'json', 'Execute', entry['sha256'],
                                                         entry['sha256'], NOW), HOST)
        assert check(entry['statement'], body, {'audience': AUDIENCE, 'service': SERVICE, 'language': 'json'},
                     [HOST.fingerprint()], NOW, {})[0] == 'accepted'
        refused_entries.append(entry)

    g.write('service-description.json', {
        'description': 'bam-service-description/1 documents (generated-service-clients design, revision 5, bam.protocol#240), '
                       'for the fixture service in ../README.md. Each document is given as an object and as the exact bytes '
                       'served (bodyBase64). A client hashes the bytes it received and never '
                       're-serializes the object. "served" is what a host serves an Execute-level caller, and '
                       'client-statement.json signs it. "fromAssembly" is what bam gen builds from the assembly. '
                       '"previous" is an older build of the served list. Every refused document comes with a valid '
                       'statement (checked as refusedStatementClient says), so a client accepts the statement and then refuses '
                       'the description for reason when its language is in languages; any other accepts it.',
        'format': DESCRIPTION_FORMAT,
        'wireFormat': WIRE_FORMAT,
        'refusedStatementClient': {'configuredAudience': AUDIENCE, 'askedService': SERVICE, 'askedLanguage': 'json',
                                   'expectedList': None, 'pinnedFingerprints': [HOST.fingerprint()],
                                   'nowUnixSeconds': NOW, 'keys': 'client-statement.json'},
        'documents': [
            document_entry('served', 'A host\'s Execute list: Read and Execute operations, proofs resolved with the host\'s '
                           'threshold (proofRequiredAtOrAbove Execute). CancelOrder (Write) is above the list.', current),
            document_entry('fromAssembly', 'Built from the assembly: every described operation; proof is "required" only '
                           'where [RequireRequestProof] is declared (CancelOrder), else "unspecified"; no '
                           'proofRequiredAtOrAbove.', from_assembly()),
            document_entry('previous', 'An older build of the served list, without PlaceOrder.', older),
            spaced_entry,
        ],
        'refused': refused_entries,
    })

    js_body = ('// Illustrative bytes only: not emitter output. A statement over a source file names the description\n'
               '// it was made from, so its two hashes differ.\n'
               'export const service = "SampleService";\n').encode('utf-8')
    js_hash = sha256_hex(js_body)
    js_body_older = ('// Illustrative bytes only: not emitter output. An older source made from the same description.\n'
                     'export const service = "SampleService";\n').encode('utf-8')
    expected = {'audience': AUDIENCE, 'service': SERVICE, 'language': 'json'}
    pins = [HOST.fingerprint()]
    BODIES.clear()

    def statement_case(name, why, outcome, reason=None, body=current_body, body_name='served', client=None, pin_set=None,
                       now=NOW, signer=HOST, signature=None, list_reported='Execute', **fields):
        line = dict(audience=AUDIENCE, service=SERVICE, language='json', list_name='Execute', body_sha256=current_hash,
                    description_sha256=current_hash, signed_at=NOW)
        line.update(fields)
        text = statement_text(**line)
        header = header_value(text, signer, signature)
        assert BODIES.setdefault(body_name, body) == body
        client = dict(expected, **(client or {}))
        pin_set = pins if pin_set is None else pin_set
        got = check(header, body, client, pin_set, now, {})
        assert got[:2] == (outcome, reason), (name, got)
        case = {
            'name': name,
            'why': why,
            'client': {'configuredAudience': client['audience'], 'askedService': client['service'],
                       'askedLanguage': client['language'], 'expectedList': client.get('list'),
                       'pinnedFingerprints': pin_set, 'nowUnixSeconds': now},
            'body': body_name,
            'statement': text,
            'statementUtf8Hex': text.encode('utf-8').hex(),
            'signingKey': signer.name,
            'header': header,
            'expect': outcome,
        }
        if outcome == 'accepted':
            case['reportedList'] = list_reported
        else:
            case['reason'] = reason
        return case

    first = statement_case('the served description', 'Every check passes. The result names the list.', 'accepted')
    first['signatureDerHex'] = b64url_decode(first['header'].split('.')[1]).hex()
    first['bodySha256'] = current_hash

    good_der = b64url_decode(first['header'].split('.')[1])
    r, s = parse_der(good_der)
    flipped = bytearray(good_der)
    flipped[-1] ^= 0x01
    tampered_body = bytes(current_body.replace(b'"access":"Execute"', b'"access":"Read"', 1))
    assert tampered_body != current_body and len(tampered_body) == len(current_body) - 3

    accepted = [
        first,
        statement_case('a source file', 'language js: the body hash is the file\'s and the description hash is the '
                       'served description\'s.', 'accepted', body=js_body, body_name='illustrative js source',
                       client={'language': 'js'}, language='js', body_sha256=js_hash),
        statement_case('the expected list named and matching', 'The caller names Execute; the statement names Execute.',
                       'accepted', client={'list': 'Execute'}),
        statement_case('a list named all', 'One list for everyone (the owner\'s other answer); the caller named none.',
                       'accepted', list_name='all', list_reported='all'),
        statement_case('signed at exactly five minutes ahead', 'The limit is inclusive: now + 300 is accepted.',
                       'accepted', signed_at=NOW + FUTURE_LIMIT),
        statement_case('a body a JSON round trip would change', 'servedSpaced: indented, reordered and escaped. Hash '
                       'the bytes received; never parse and re-serialize before hashing.', 'accepted', body=spaced_body,
                       body_name='servedSpaced', body_sha256=sha256_hex(spaced_body),
                       description_sha256=sha256_hex(spaced_body)),
        statement_case('signed by next, with both keys pinned', 'During a planned key change the operator pins current '
                       'and next; a statement signed after next became current verifies.', 'accepted', signer=HOST_NEXT,
                       pin_set=[HOST.fingerprint(), HOST_NEXT.fingerprint()]),
    ]
    # The README names this case as the one with a high S (signatures are not normalized); keep it so.
    high_s = [case for case in accepted if case['name'] == 'a list named all'][0]
    assert parse_der(b64url_decode(high_s['header'].split('.')[1]))[1] > g.N // 2, 'a list named all lost its high S'
    refused = [
        statement_case('a tampered description', 'The body served is not the body signed: one operation\'s access '
                       'was changed after signing. Check 4.', 'refused', 'body-hash', body=tampered_body,
                       body_name='served, tampered'),
        statement_case('a wrong statement version', 'The first line is BAM-CLIENT-STATEMENT-2. Signed over this text '
                       'with the pinned key, so only the version refuses it.', 'refused', 'version',
                       tag='BAM-CLIENT-STATEMENT-2'),
        statement_case('signed by a key that is not pinned', 'A good signature by another key. Check 1.', 'refused',
                       'signature', signer=STRANGER),
        statement_case('a corrupted signature', 'The last byte of the DER signature is flipped. Check 1.', 'refused',
                       'signature', signature=bytes(flipped)),
        statement_case('a raw r||s signature', 'The signature is the 64-byte r||s form, not DER. Check 1.', 'refused',
                       'signature', signature=g.raw(r, s)),
        statement_case('another audience', 'Signed for https://elsewhere.example.test. Check 2.', 'refused', 'audience',
                       audience='https://elsewhere.example.test'),
        statement_case('another service', 'Signed for AdminService; the client asked for SampleService. Check 3.',
                       'refused', 'service', service='AdminService'),
        statement_case('another language', 'Signed as js; the client asked for json. Check 3.', 'refused', 'language',
                       language='js'),
        statement_case('another list than the one expected', 'The caller named Read; the statement names Execute. '
                       'Check 3.', 'refused', 'list', client={'list': 'Read'}),
        statement_case('a body hash in upper case', 'Hashes are lower-case hex and compared exactly. Check 4.',
                       'refused', 'body-hash', body_sha256=current_hash.upper(), description_sha256=current_hash.upper()),
        statement_case('a description hash that is not the body hash', 'For json the two hashes are the same.',
                       'refused', 'description-hash', description_sha256=older_hash),
        statement_case('signed more than five minutes ahead', 'now + 301. Check 5.', 'refused', 'future',
                       signed_at=NOW + FUTURE_LIMIT + 1),
        statement_case('a trailing newline', 'Nine lines: the statement has no trailing newline. Signed over this text.',
                       'refused', 'malformed', audience=AUDIENCE, signed_at=str(NOW) + '\n'),
        statement_case('a CRLF line ending', 'Lines are joined by \\n only: the list line ends in \\r and the caller '
                       'names no list, so nothing but the line ending refuses it. Signed over this text.', 'refused',
                       'malformed', list_name='Execute\r'),
        statement_case('signed at with a leading zero', 'signed at is plain decimal. Signed over this text.', 'refused',
                       'malformed', signed_at='0' + str(NOW)),
    ]
    missing = {'name': 'no statement', 'why': 'The Bam-Client-Statement header is missing.',
               'client': dict(first['client']), 'body': 'served',
               'header': None, 'expect': 'refused', 'reason': 'missing-statement'}
    assert check(None, current_body, expected, pins, NOW, {})[:2] == ('refused', 'missing-statement')
    seven = statement_text(AUDIENCE, SERVICE, 'json', 'Execute', current_hash, current_hash, NOW).rsplit('\n', 1)[0]
    seven_header = header_value(seven, HOST)
    assert check(seven_header, current_body, expected, pins, NOW, {})[:2] == ('refused', 'malformed')
    seven_case = {'name': 'seven lines', 'why': 'The signed at line is missing. Signed over this text.',
                  'client': dict(first['client']), 'body': 'served',
                  'statement': seven, 'statementUtf8Hex': seven.encode('utf-8').hex(), 'signingKey': HOST.name,
                  'header': seven_header, 'expect': 'refused', 'reason': 'malformed'}
    no_dot = first['header'].replace('.', '')
    assert check(no_dot, current_body, expected, pins, NOW, {})[:2] == ('refused', 'malformed')
    no_dot_case = {'name': 'a header without the dot', 'why': 'The header is <statement>.<signature>.',
                   'client': dict(first['client']), 'body': 'served',
                   'header': no_dot, 'expect': 'refused', 'reason': 'malformed'}
    statement_part, signature_part = first['header'].split('.')
    padded = statement_part + '=' * (-len(statement_part) % 4) + '.' + signature_part + '=' * (-len(signature_part) % 4)
    assert '=' in padded
    assert check(padded, current_body, expected, pins, NOW, {})[:2] == ('refused', 'malformed')
    padded_case = {'name': 'a padded header', 'why': 'The first case\'s header with = padding added. base64url here has '
                   'no padding.', 'client': dict(first['client']), 'body': 'served', 'header': padded,
                   'expect': 'refused', 'reason': 'malformed'}
    refused = [missing] + refused + [seven_case, no_dot_case, padded_case]

    def step(signed_at, now, body, body_name, outcome, reason=None, list_name='Execute', client_list=None,
             language='json', service=SERVICE, signer=HOST, signed_body=None, audience=AUDIENCE):
        assert BODIES.setdefault(body_name, body) == body
        body_hash = sha256_hex(body if signed_body is None else signed_body)
        description_hash = body_hash if language == 'json' else current_hash
        text = statement_text(audience, service, language, list_name, body_hash, description_hash, signed_at)
        return {'nowUnixSeconds': now, 'configuredAudience': audience, 'askedService': service, 'askedLanguage': language, 'expectedList': client_list,
                'body': body_name, 'statement': text, 'signingKey': signer.name, 'header': header_value(text, signer),
                'expect': outcome, 'reason': reason}

    sequences = [
        ('a time too far ahead is refused and not remembered', 'Had the first time been remembered, the second '
         'statement (older than it, another body) would be refused by check 6.',
         [step(NOW + 3600, NOW, current_body, 'served', 'refused', 'future'),
          step(NOW - 60, NOW, older_body, 'previous', 'accepted')]),
        ('an older statement with the same body is accepted', 'Two copies of one host signed the same body seconds apart.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, current_body, 'served', 'accepted')]),
        ('an older statement with another body is refused', 'A replay of an older build after a newer one was accepted. '
         'Check 6.', [step(NOW, NOW, current_body, 'served', 'accepted'),
                      step(NOW - 10, NOW, older_body, 'previous', 'refused', 'older')]),
        ('a newer statement is accepted', 'A restart or rollback signs with a newer time.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW + 60, NOW + 60, older_body, 'previous', 'accepted')]),
        ('a change of list is accepted, reported, and remembered per list', 'The caller named no list. The second '
         'statement names Read after Execute was accepted for the same audience, service and language: it is '
         'accepted, the result names both lists (listChange), and check 6 starts fresh for Read, so its older time '
         'is not refused.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, older_body, 'previous', 'accepted', list_name='Read'),
          step(NOW + 10, NOW + 10, current_body, 'served', 'accepted')]),
        ('the newest time is kept', 'Accepting an older statement with the same body does not lower the remembered '
         'time: it stays at the newest. A client that keeps the last accepted time instead accepts the replay of '
         'previous at NOW - 10. Check 6.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 20, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, older_body, 'previous', 'refused', 'older')]),
        ('an equal time with another body is accepted', '"Not older than" accepts an equal time: two copies of a host '
         'may sign different bodies in one second.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW, NOW, older_body, 'previous', 'accepted'),
          step(NOW - 10, NOW, older_body, 'previous', 'accepted')]),
        ('the same body again raises the time', 'Accepting the same body at a newer time raises the remembered time. '
         'A client that returns early on "same body" keeps NOW and accepts the replay of previous at NOW + 30. '
         'Check 6.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW + 60, NOW + 60, current_body, 'served', 'accepted'),
          step(NOW + 30, NOW + 60, older_body, 'previous', 'refused', 'older')]),
        ('check 6 applies to source files, by body hash', 'language js: source B at NOW, then another source A made '
         'from the same description at NOW - 10. Both name the served description\'s hash, so a client that compares '
         'description hashes, or applies check 6 to json only, accepts A.',
         [step(NOW, NOW, js_body, 'illustrative js source', 'accepted', language='js'),
          step(NOW - 10, NOW, js_body_older, 'illustrative js source, older', 'refused', 'older', language='js')]),
        ('a change of list is compared within one audience, service and language', 'Execute json at NOW, then Read '
         'js at NOW + 10 (another language: no change reported), then Read json at NOW + 20 (a change from Execute). '
         'A client with one last list for everything reports the wrong change at each step.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW + 10, NOW + 10, js_body, 'illustrative js source', 'accepted', language='js', list_name='Read'),
          step(NOW + 20, NOW + 20, older_body, 'previous', 'accepted', list_name='Read'),
          step(NOW + 30, NOW + 30, older_body, 'previous', 'accepted', service='OtherService'),
          step(NOW + 40, NOW + 40, older_body, 'previous', 'accepted', list_name='Read',
               audience='https://other.example.test')]),
        ('a statement has no maximum age', 'Both are hours old by the client\'s clock (NOW) and both are accepted: '
         'check 5 limits only the future. The remembered time is NOW - 86400, the statement\'s, not the clock\'s, so '
         'the second, signed later, is not older.',
         [step(NOW - 86400, NOW, current_body, 'served', 'accepted'),
          step(NOW - 43200, NOW, older_body, 'previous', 'accepted')]),
        ('the remembered time is signed at, even ahead of the clock', 'served at NOW + 200 (within five minutes) is '
         'accepted and remembered as NOW + 200, not as the clock\'s NOW, so previous at NOW + 100 is older.',
         [step(NOW + 200, NOW, current_body, 'served', 'accepted'),
          step(NOW + 100, NOW, older_body, 'previous', 'refused', 'older')]),
        ('a replay one second older is refused', 'Check 6 has no tolerance.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 1, NOW, older_body, 'previous', 'refused', 'older')]),
        ('a refused statement does not change the last list', 'The Read statement is refused (signature), so the '
         'last list stays Execute and the next Execute statement reports no change.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW + 5, NOW + 5, older_body, 'previous', 'refused', 'signature', list_name='Read', signer=STRANGER),
          step(NOW + 10, NOW + 10, current_body, 'served', 'accepted')]),
        ('times are remembered per language', 'json and js are kept apart: an older js statement is judged against '
         'js only.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, js_body, 'illustrative js source', 'accepted', language='js')]),
        ('times are remembered per service', 'An older statement for another service is judged against that service '
         'only.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, older_body, 'previous', 'accepted', service='OtherService')]),
        ('a statement refused for its signature is not remembered', 'Its time (NOW + 60) must not be kept, or the good '
         'statement after it, for another body, would be refused as older.',
         [step(NOW + 60, NOW, older_body, 'previous', 'refused', 'signature', signer=STRANGER),
          step(NOW, NOW, current_body, 'served', 'accepted')]),
        ('a statement refused for its body hash is not remembered', 'It signs previous\'s hash at NOW + 60 but the '
         'body received is served. Its time must not be kept, or the good statement after it would '
         'be refused as older. The good statement is servedSpaced, whose hash differs from both the one signed and the '
         'body received in step 1, so no same-body exception can accept it.',
         [step(NOW + 60, NOW, current_body, 'served', 'refused', 'body-hash', signed_body=older_body),
          step(NOW, NOW, spaced_body, 'servedSpaced', 'accepted')]),
        ('a return to an older body is refused', 'The same-body exception compares only with the body of the newest '
         'accepted statement. After served at NOW and previous at NOW + 60, a replay of served at NOW is refused, '
         'though served was accepted once. Check 6.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW + 60, NOW + 60, older_body, 'previous', 'accepted'),
          step(NOW, NOW + 60, current_body, 'served', 'refused', 'older')]),
        ('a refused replay sent twice is refused twice', 'A statement refused as older is not remembered, so sending '
         'it again changes nothing.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, older_body, 'previous', 'refused', 'older'),
          step(NOW - 10, NOW, older_body, 'previous', 'refused', 'older')]),
        ('a return to an earlier list uses that list\'s time', 'A change of list does not forget the times kept for '
         'other lists: back on Execute, previous at NOW - 10 is older than Execute\'s NOW.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, older_body, 'previous', 'accepted', list_name='Read'),
          step(NOW - 10, NOW, older_body, 'previous', 'refused', 'older')]),
        ('times are remembered per audience', 'An older statement for another configured audience is judged against '
         'that audience only.',
         [step(NOW, NOW, current_body, 'served', 'accepted'),
          step(NOW - 10, NOW, older_body, 'previous', 'accepted', audience='https://other.example.test')]),
    ]
    sequence_entries = []
    for name, why, steps in sequences:
        remembered = {}
        for entry in steps:
            got = check(entry['header'], BODIES[entry['body']],
                        dict(expected, audience=entry['configuredAudience'], list=entry['expectedList'], service=entry['askedService'],
                             language=entry['askedLanguage']), pins, entry['nowUnixSeconds'], remembered)
            assert got[:2] == (entry['expect'], entry['reason']), (name, got)
            if entry['reason'] is None:
                del entry['reason']
                entry['reportedList'] = got[2]
                entry['listChange'] = got[3]
        sequence_entries.append({'name': name, 'why': why,
                                 'client': {'pinnedFingerprints': pins},
                                 'steps': steps})

    g.write('client-statement.json', {
        'description': 'BAM-CLIENT-STATEMENT-1 (generated-service-clients design, revision 5, section "Signing"; '
                       'bam.protocol#237). The statement is UTF-8, eight lines joined by \\n with no trailing newline. '
                       'The header Bam-Client-Statement is base64url(statement bytes) "." base64url(DER signature), '
                       'base64url without padding. The signature is ECDSA P-256 with SHA-256 over the statement bytes, '
                       'by the host key; a pin is the key fingerprint (keys.json). Each case gives what the client was '
                       'configured with and asked for, the body it received, the header, and the outcome. reason labels '
                       'which check refuses; the labels are these vectors\' names, not wire values. Each sequence starts '
                       'with nothing remembered and runs its steps in order on one client; each step says what was asked for and '
                       'which key signed it, with the audience the client was configured with. A refused statement is never remembered. An accepted step gives reportedList and '
                       'listChange (null, or the list last accepted for that audience, service and language and the new '
                       'one, when they differ). body names an entry of bodies (base64); '
                       '"served" and "previous" are the documents of the same names in service-description.json.',
        'statementTag': STATEMENT_TAG,
        'futureLimitSeconds': FUTURE_LIMIT,
        'bodies': {name: g.b64(body) for name, body in BODIES.items()},
        'keys': [dict(key.describe(), spkiBase64url=g.b64url(key.spki)) for key in (HOST, HOST_NEXT, STRANGER)],
        'accepted': accepted,
        'refused': refused,
        'sequences': sequence_entries,
    })
