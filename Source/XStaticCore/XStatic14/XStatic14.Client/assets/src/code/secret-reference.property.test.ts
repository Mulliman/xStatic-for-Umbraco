/**
 * Property-based (fuzz) tests for the secret reference helpers. fast-check generates thousands of random values and
 * allow-list patterns and checks rules that must hold for all of them, which finds edge cases example tests miss.
 * The allow-list decides which environment variables and configuration keys a value may read, so the wildcard
 * matcher in particular has to be exact.
 */
import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';
import { findSecretReferences, isSecretNameAllowed, matchesSecretPattern } from './secret-reference';

/** One UTF-16 code unit upper-cased, keeping its length, the way the server's char.ToUpperInvariant does. */
function upperChar(ch: string): string {
	const upper = ch.toUpperCase();
	return upper.length === 1 ? upper : ch;
}

/** A slow but obviously correct wildcard matcher to check the fast one against. */
function referenceMatch(name: string, pattern: string): boolean {
	const n = name; // compared by UTF-16 code unit, as on the server
	const p = pattern.trim();
	const memo = new Map<string, boolean>();

	const match = (ni: number, pi: number): boolean => {
		const key = `${ni},${pi}`;
		const cached = memo.get(key);
		if (cached !== undefined) return cached;

		let result: boolean;
		if (pi === p.length) {
			result = ni === n.length;
		} else if (p[pi] === '*') {
			result = match(ni, pi + 1) || (ni < n.length && match(ni + 1, pi));
		} else {
			result = ni < n.length && (p[pi] === '?' || upperChar(p[pi]) === upperChar(n[ni])) && match(ni + 1, pi + 1);
		}

		memo.set(key, result);
		return result;
	};

	return match(0, 0);
}

// Names and patterns drawn mostly from a small alphabet so that matches actually happen, plus any string at all.
// Includes '*' and '?', which can appear in a name as well as a pattern.
const nameChars = fc.constantFrom('A', 'b', 'X', '_', ':', '1', 'ß', 'ı', 'ﬁ', 'é', '*', '?');
const smallName = fc.string({ unit: nameChars, maxLength: 12 });
const smallPattern = fc.string({ unit: fc.oneof(nameChars, fc.constantFrom('*', '?', ' ')), maxLength: 10 });
const anyName = fc.oneof(smallName, fc.string({ unit: 'grapheme', maxLength: 20 }));
const anyPattern = fc.oneof(smallPattern, fc.string({ unit: 'grapheme', maxLength: 12 }));

describe('matchesSecretPattern (property-based)', () => {
	it('agrees with a reference wildcard matcher for any name and pattern', async () => {
		await fc.assert(
			fc.property(anyName, anyPattern, (name, pattern) => {
				expect(matchesSecretPattern(name, pattern)).toBe(referenceMatch(name, pattern));
			}),
			{ numRuns: 5000 },
		);
	});

	it('matches every name against "*", and a name against itself', async () => {
		await fc.assert(
			fc.property(smallName, (name) => {
				expect(matchesSecretPattern(name, '*')).toBe(true);
				expect(matchesSecretPattern(name, name)).toBe(true);
			}),
		);
	});

	it('matches a prefix pattern exactly when the name starts with the prefix', async () => {
		await fc.assert(
			fc.property(smallName, smallName, (prefix, rest) => {
				const safePrefix = prefix.trim();
				expect(matchesSecretPattern(safePrefix + rest, `${safePrefix}*`)).toBe(true);
			}),
		);
	});

	it('only lets "?" stand for exactly one character', async () => {
		await fc.assert(
			fc.property(smallName, (name) => {
				expect(matchesSecretPattern(name, '?'.repeat(name.length))).toBe(true);
				expect(matchesSecretPattern(name, '?'.repeat(name.length + 1))).toBe(false);
			}),
		);
	});
});

describe('isSecretNameAllowed (property-based)', () => {
	it('allows nothing when the allow-list is empty or blank', async () => {
		const blankList = fc.array(fc.constantFrom('', ' ', '  ', '\t'), { maxLength: 4 });
		await fc.assert(
			fc.property(anyName, blankList, (name, patterns) => {
				expect(isSecretNameAllowed(name, patterns)).toBe(false);
				expect(isSecretNameAllowed(name, null)).toBe(false);
			}),
		);
	});

	it('allows a name exactly when one of the patterns matches it', async () => {
		await fc.assert(
			fc.property(anyName, fc.array(anyPattern, { maxLength: 4 }), (name, patterns) => {
				const expected = patterns.some((pattern) => pattern.trim() !== '' && referenceMatch(name, pattern));
				expect(isSecretNameAllowed(name, patterns)).toBe(expected);
			}),
			{ numRuns: 2000 },
		);
	});
});

describe('findSecretReferences (property-based)', () => {
	const refName = fc
		.string({ unit: fc.constantFrom('A', 'z', '_', ':', '1', '-', '.'), minLength: 1, maxLength: 16 })
		.filter((s) => s.trim() !== '');
	const source = fc.constantFrom('env', 'config', 'ENV', 'Config');
	// Text between references that can't start, end or escape one.
	const filler = fc.string({ unit: fc.constantFrom('a', ' ', '/', ':', '@', '.', '}'), maxLength: 8 });

	it('never throws, whatever the value', async () => {
		await fc.assert(
			fc.property(fc.anything(), (value) => {
				expect(Array.isArray(findSecretReferences(value))).toBe(true);
			}),
		);
		await fc.assert(
			fc.property(fc.string({ unit: fc.constantFrom('$', '{', '}', 'e', 'n', 'v', ':', 'X', ' '), maxLength: 40 }), (value) => {
				for (const reference of findSecretReferences(value)) {
					expect(reference.name.trim()).toBe(reference.name);
					expect(reference.name).not.toBe('');
					expect(reference.name).not.toContain('{');
				}
			}),
			{ numRuns: 5000 },
		);
	});

	it('finds every reference written into a value, in order', async () => {
		const part = fc.record({ source, name: refName, before: filler });
		await fc.assert(
			fc.property(fc.array(part, { maxLength: 5 }), filler, (parts, tail) => {
				const value = parts.map((p) => `${p.before}\${${p.source}:${p.name}}`).join('') + tail;
				expect(findSecretReferences(value)).toEqual(
					parts.map((p) => ({ source: p.source.toLowerCase(), name: p.name.trim() })),
				);
			}),
		);
	});

	it('never finds a reference that has been escaped with $${', async () => {
		const part = fc.record({ source, name: refName, before: filler });
		await fc.assert(
			fc.property(fc.array(part, { maxLength: 5 }), (parts) => {
				const value = parts.map((p) => `${p.before}$\${${p.source}:${p.name}}`).join('');
				expect(findSecretReferences(value)).toEqual([]);
			}),
		);
	});
});
