/** "3511KZ" / "3511 kz" → "3511 KZ"; anything that isn't a 6-character Dutch postcode is returned unchanged. */
export function formatPostcode(pc: string) {
  const s = pc.replace(/\s+/g, '').toUpperCase()
  return /^\d{4}[A-Z]{2}$/.test(s) ? `${s.slice(0, 4)} ${s.slice(4)}` : pc
}
