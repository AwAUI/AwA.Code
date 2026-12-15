#!/usr/bin/env python3
"""Validate API v1 translations against AwA.Code's exported source and write a data-only VSIX."""

import argparse
from collections import Counter
import json
from pathlib import Path
import re
import unicodedata
from xml.sax.saxutils import escape, quoteattr
from zipfile import ZIP_DEFLATED, ZipFile


MAX_BYTES = 256 * 1024
SAFE_MANIFEST_FIELDS = set('publisher name version displayName description engines contributes categories '
                           'keywords license homepage repository bugs preview private pricing extensionKind'.split())


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_json(path):
    def unique_fields(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), f'{path}: duplicate JSON key')
        return result

    data = path.read_bytes()
    require(0 < len(data) <= MAX_BYTES, f'{path}: expected no more than 256 KiB')
    value = json.loads(data.decode('utf-8-sig'), object_pairs_hook=unique_fields)
    require(isinstance(value, dict), f'{path}: expected an object')
    return value, data


def plain(value, limit):
    return (isinstance(value, str) and value.strip() and len(value.encode('utf-16-le')) // 2 <= limit
            and all(c not in '<>' and unicodedata.category(c) not in ('Cc', 'Cf') for c in value))


def placeholders(text):
    token = r'\{[0-9]\}'
    require(not re.search(r'[{}]', re.sub(token, '', text)), 'Invalid placeholder syntax')
    return Counter(re.findall(token, text))


def package(folder, source_file, output):
    manifest, manifest_bytes = read_json(folder / 'package.json')
    require(not manifest.keys() - SAFE_MANIFEST_FIELDS, 'Unexpected package.json fields; this must be data-only')
    for key in ('publisher', 'name'):
        require(re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_-]*', manifest[key]), f'Invalid {key}')
    require(re.fullmatch(r'\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?', manifest['version']), 'Invalid version')
    require(plain(manifest['engines']['vscode'], 128), 'Missing engines.vscode')
    contribution = manifest['contributes']
    kind = 'awacode.languagePacks'
    require(list(contribution) == [kind] and isinstance(contribution[kind], list) and len(contribution[kind]) == 1,
            'Expected one AwA.Code language pack and no other contributions')
    pack = contribution[kind][0]
    require(set(pack) == {'locale', 'languageName', 'localizedLanguageName', 'catalogApiVersion', 'path'} and
            type(pack['catalogApiVersion']) is int and pack['catalogApiVersion'] == 1, 'Expected a catalog API v1 declaration')
    require(plain(pack['locale'], 85) and plain(pack['languageName'], 80) and plain(pack['localizedLanguageName'], 80),
            'Invalid locale or language names')
    catalog_path = pack['path'].removeprefix('./')
    require(re.fullmatch(r'translations/[A-Za-z0-9_-]+\.json', catalog_path) and len(catalog_path) <= 120,
            'Invalid catalog path')
    catalog, catalog_bytes = read_json(folder / catalog_path)
    source, _ = read_json(source_file)
    require(0 < len(catalog) <= 2048, 'Expected 1 to 2048 translations')
    for key, text in catalog.items():
        require(key in source, f'{key}: unknown or protected key')
        require(plain(text, 4096), f'{key}: expected plain text (omit untranslated entries)')
        require(placeholders(text) == placeholders(source[key]), f'{key}: placeholders differ from the source')

    identity = ' '.join(f'{xml_name}={quoteattr(manifest[key])}' for xml_name, key in
                        [('Publisher', 'publisher'), ('Id', 'name'), ('Version', 'version')])
    categories = manifest.get('categories', [])
    keywords = manifest.get('keywords', [])
    for items in (categories, keywords):
        require(isinstance(items, list) and all(plain(item, 80) and ',' not in item for item in items),
                'Categories and keywords must be lists of short plain-text values')
    display_name = escape(manifest.get('displayName', manifest['name']))
    description = escape(manifest.get('description', ''))
    metadata = f'''<?xml version="1.0" encoding="utf-8"?>
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity {identity} Language="en-US" />
    <DisplayName>{display_name}</DisplayName>
    <Description xml:space="preserve">{description}</Description>
    <Categories>{escape(','.join(categories))}</Categories>
    <Tags>{escape(','.join(keywords))}</Tags>
    <Properties><Property Id="Microsoft.VisualStudio.Code.Engine" Value={quoteattr(manifest['engines']['vscode'])} /></Properties>
  </Metadata>
  <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code" /></Installation>
  <Assets><Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true" /></Assets>
</PackageManifest>'''
    types = '''<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="json" ContentType="application/json" />
  <Default Extension="vsixmanifest" ContentType="text/xml" />
</Types>'''
    with ZipFile(output, 'w', compression=ZIP_DEFLATED) as vsix:
        vsix.writestr('[Content_Types].xml', types)
        vsix.writestr('extension.vsixmanifest', metadata)
        vsix.writestr('extension/package.json', manifest_bytes)
        vsix.writestr(f'extension/{catalog_path}', catalog_bytes)
    print(f'{output} ({len(catalog)}/{len(source)} public messages translated)')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('folder', type=Path, help='directory containing package.json and the translations directory')
    parser.add_argument('source', type=Path, help='JSON from AwA.Code --export-language-pack-source')
    parser.add_argument('output', type=Path, help='VSIX output file')
    args = parser.parse_args()
    try:
        package(args.folder, args.source, args.output)
    except (ValueError, KeyError, TypeError, AttributeError, OSError) as exc:
        parser.error(str(exc))
