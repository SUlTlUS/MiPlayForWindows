//! Pure-`std` MiPlay SafetyData v1 cipher (AES-128-CBC + manual zero padding +
//! CRC-32/MPEG-2 byte-reversed integrity) and Type-1 MD5 key derivation.
//!
//! Matches `MiPlaySafetyDataCodec.cs`, `MiPlaySafetyDataSessionCipher.cs`, and
//! `MiPlaySafetyKeyDerivation.cs` byte-for-byte with zero external crates.

use crate::mpeg_ts::mpeg_crc32;

pub const AES_BLOCK_LEN: usize = 16;
const VERSION1_HEADER_LEN: usize = 9;
const VERSION1_HEADER_LEN_MINUS_TWO: u16 = (VERSION1_HEADER_LEN - 2) as u16;
const VERSION1: u8 = 1;
const FLAG_ENCRYPTION: u8 = 0x80;
const FLAG_PADDING_LEN: u8 = 0x40;
const FLAG_INTEGRITY: u8 = 0x20;
const VERSION1_FLAGS: u8 = FLAG_ENCRYPTION | FLAG_PADDING_LEN | FLAG_INTEGRITY;

// --- FIPS 197 AES-128 ---

const SBOX: [u8; 256] = [
    0x63, 0x7c, 0x77, 0x7b, 0xf2, 0x6b, 0x6f, 0xc5, 0x30, 0x01, 0x67, 0x2b, 0xfe, 0xd7, 0xab, 0x76,
    0xca, 0x82, 0xc9, 0x7d, 0xfa, 0x59, 0x47, 0xf0, 0xad, 0xd4, 0xa2, 0xaf, 0x9c, 0xa4, 0x72, 0xc0,
    0xb7, 0xfd, 0x93, 0x26, 0x36, 0x3f, 0xf7, 0xcc, 0x34, 0xa5, 0xe5, 0xf1, 0x71, 0xd8, 0x31, 0x15,
    0x04, 0xc7, 0x23, 0xc3, 0x18, 0x96, 0x05, 0x9a, 0x07, 0x12, 0x80, 0xe2, 0xeb, 0x27, 0xb2, 0x75,
    0x09, 0x83, 0x2c, 0x1a, 0x1b, 0x6e, 0x5a, 0xa0, 0x52, 0x3b, 0xd6, 0xb3, 0x29, 0xe3, 0x2f, 0x84,
    0x53, 0xd1, 0x00, 0xed, 0x20, 0xfc, 0xb1, 0x5b, 0x6a, 0xcb, 0xbe, 0x39, 0x4a, 0x4c, 0x58, 0xcf,
    0xd0, 0xef, 0xaa, 0xfb, 0x43, 0x4d, 0x33, 0x85, 0x45, 0xf9, 0x02, 0x7f, 0x50, 0x3c, 0x9f, 0xa8,
    0x51, 0xa3, 0x40, 0x8f, 0x92, 0x9d, 0x38, 0xf5, 0xbc, 0xb6, 0xda, 0x21, 0x10, 0xff, 0xf3, 0xd2,
    0xcd, 0x0c, 0x13, 0xec, 0x5f, 0x97, 0x44, 0x17, 0xc4, 0xa7, 0x7e, 0x3d, 0x64, 0x5d, 0x19, 0x73,
    0x60, 0x81, 0x4f, 0xdc, 0x22, 0x2a, 0x90, 0x88, 0x46, 0xee, 0xb8, 0x14, 0xde, 0x5e, 0x0b, 0xdb,
    0xe0, 0x32, 0x3a, 0x0a, 0x49, 0x06, 0x24, 0x5c, 0xc2, 0xd3, 0xac, 0x62, 0x91, 0x95, 0xe4, 0x79,
    0xe7, 0xc8, 0x37, 0x6d, 0x8d, 0xd5, 0x4e, 0xa9, 0x6c, 0x56, 0xf4, 0xea, 0x65, 0x7a, 0xae, 0x08,
    0xba, 0x78, 0x25, 0x2e, 0x1c, 0xa6, 0xb4, 0xc6, 0xe8, 0xdd, 0x74, 0x1f, 0x4b, 0xbd, 0x8b, 0x8a,
    0x70, 0x3e, 0xb5, 0x66, 0x48, 0x03, 0xf6, 0x0e, 0x61, 0x35, 0x57, 0xb9, 0x86, 0xc1, 0x1d, 0x9e,
    0xe1, 0xf8, 0x98, 0x11, 0x69, 0xd9, 0x8e, 0x94, 0x9b, 0x1e, 0x87, 0xe9, 0xce, 0x55, 0x28, 0xdf,
    0x8c, 0xa1, 0x89, 0x0d, 0xbf, 0xe6, 0x42, 0x68, 0x41, 0x99, 0x2d, 0x0f, 0xb0, 0x54, 0xbb, 0x16,
];

const INV_SBOX: [u8; 256] = [
    0x52, 0x09, 0x6a, 0xd5, 0x30, 0x36, 0xa5, 0x38, 0xbf, 0x40, 0xa3, 0x9e, 0x81, 0xf3, 0xd7, 0xfb,
    0x7c, 0xe3, 0x39, 0x82, 0x9b, 0x2f, 0xff, 0x87, 0x34, 0x8e, 0x43, 0x44, 0xc4, 0xde, 0xe9, 0xcb,
    0x54, 0x7b, 0x94, 0x32, 0xa6, 0xc2, 0x23, 0x3d, 0xee, 0x4c, 0x95, 0x0b, 0x42, 0xfa, 0xc3, 0x4e,
    0x08, 0x2e, 0xa1, 0x66, 0x28, 0xd9, 0x24, 0xb2, 0x76, 0x5b, 0xa2, 0x49, 0x6d, 0x8b, 0xd1, 0x25,
    0x72, 0xf8, 0xf6, 0x64, 0x86, 0x68, 0x98, 0x16, 0xd4, 0xa4, 0x5c, 0xcc, 0x5d, 0x65, 0xb6, 0x92,
    0x6c, 0x70, 0x48, 0x50, 0xfd, 0xed, 0xb9, 0xda, 0x5e, 0x15, 0x46, 0x57, 0xa7, 0x8d, 0x9d, 0x84,
    0x90, 0xd8, 0xab, 0x00, 0x8c, 0xbc, 0xd3, 0x0a, 0xf7, 0xe4, 0x58, 0x05, 0xb8, 0xb3, 0x45, 0x06,
    0xd0, 0x2c, 0x1e, 0x8f, 0xca, 0x3f, 0x0f, 0x02, 0xc1, 0xaf, 0xbd, 0x03, 0x01, 0x13, 0x8a, 0x6b,
    0x3a, 0x91, 0x11, 0x41, 0x4f, 0x67, 0xdc, 0xea, 0x97, 0xf2, 0xcf, 0xce, 0xf0, 0xb4, 0xe6, 0x73,
    0x96, 0xac, 0x74, 0x22, 0xe7, 0xad, 0x35, 0x85, 0xe2, 0xf9, 0x37, 0xe8, 0x1c, 0x75, 0xdf, 0x6e,
    0x47, 0xf1, 0x1a, 0x71, 0x1d, 0x29, 0xc5, 0x89, 0x6f, 0xb7, 0x62, 0x0e, 0xaa, 0x18, 0xbe, 0x1b,
    0xfc, 0x56, 0x3e, 0x4b, 0xc6, 0xd2, 0x79, 0x20, 0x9a, 0xdb, 0xc0, 0xfe, 0x78, 0xcd, 0x5a, 0xf4,
    0x1f, 0xdd, 0xa8, 0x33, 0x88, 0x07, 0xc7, 0x31, 0xb1, 0x12, 0x10, 0x59, 0x27, 0x80, 0xec, 0x5f,
    0x60, 0x51, 0x7f, 0xa9, 0x19, 0xb5, 0x4a, 0x0d, 0x2d, 0xe5, 0x7a, 0x9f, 0x93, 0xc9, 0x9c, 0xef,
    0xa0, 0xe0, 0x3b, 0x4d, 0xae, 0x2a, 0xf5, 0xb0, 0xc8, 0xeb, 0xbb, 0x3c, 0x83, 0x53, 0x99, 0x61,
    0x17, 0x2b, 0x04, 0x7e, 0xba, 0x77, 0xd6, 0x26, 0xe1, 0x69, 0x14, 0x63, 0x55, 0x21, 0x0c, 0x7d,
];

const RCON: [u8; 10] = [0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1b, 0x36];

#[inline]
fn xtime(x: u8) -> u8 {
    (x << 1) ^ (((x >> 7) & 1) * 0x1b)
}

#[inline]
fn gf_mul(mut a: u8, mut b: u8) -> u8 {
    let mut p = 0u8;
    for _ in 0..8 {
        if (b & 1) != 0 {
            p ^= a;
        }
        a = xtime(a);
        b >>= 1;
    }
    p
}

fn aes128_expand_key(key: &[u8; 16]) -> [[u8; 16]; 11] {
    let mut rk = [[0u8; 16]; 11];
    rk[0] = *key;
    for r in 1..=10 {
        let prev = rk[r - 1];
        let mut next = [0u8; 16];
        let mut t = [SBOX[prev[13] as usize], SBOX[prev[14] as usize], SBOX[prev[15] as usize], SBOX[prev[12] as usize]];
        t[0] ^= RCON[r - 1];
        for i in 0..4 {
            next[i] = prev[i] ^ t[i];
        }
        for i in 4..16 {
            next[i] = prev[i] ^ next[i - 4];
        }
        rk[r] = next;
    }
    rk
}

#[inline]
fn add_round_key(s: &mut [u8; 16], rk: &[u8; 16]) {
    for i in 0..16 {
        s[i] ^= rk[i];
    }
}

pub fn aes128_encrypt_block(key: &[u8; 16], block: &[u8; 16]) -> [u8; 16] {
    let rk = aes128_expand_key(key);
    let mut s = *block;
    add_round_key(&mut s, &rk[0]);
    for round in 1..10 {
        for b in &mut s {
            *b = SBOX[*b as usize];
        }
        // ShiftRows
        s = [
            s[0], s[5], s[10], s[15],
            s[4], s[9], s[14], s[3],
            s[8], s[13], s[2], s[7],
            s[12], s[1], s[6], s[11],
        ];
        // MixColumns
        for c in (0..16).step_by(4) {
            let (a0, a1, a2, a3) = (s[c], s[c + 1], s[c + 2], s[c + 3]);
            let t = a0 ^ a1 ^ a2 ^ a3;
            s[c] ^= t ^ xtime(a0 ^ a1);
            s[c + 1] ^= t ^ xtime(a1 ^ a2);
            s[c + 2] ^= t ^ xtime(a2 ^ a3);
            s[c + 3] ^= t ^ xtime(a3 ^ a0);
        }
        add_round_key(&mut s, &rk[round]);
    }
    for b in &mut s {
        *b = SBOX[*b as usize];
    }
    s = [
        s[0], s[5], s[10], s[15],
        s[4], s[9], s[14], s[3],
        s[8], s[13], s[2], s[7],
        s[12], s[1], s[6], s[11],
    ];
    add_round_key(&mut s, &rk[10]);
    s
}

pub fn aes128_decrypt_block(key: &[u8; 16], block: &[u8; 16]) -> [u8; 16] {
    let rk = aes128_expand_key(key);
    let mut s = *block;
    add_round_key(&mut s, &rk[10]);
    for round in (1..10).rev() {
        // InvShiftRows
        s = [
            s[0], s[13], s[10], s[7],
            s[4], s[1], s[14], s[11],
            s[8], s[5], s[2], s[15],
            s[12], s[9], s[6], s[3],
        ];
        for b in &mut s {
            *b = INV_SBOX[*b as usize];
        }
        add_round_key(&mut s, &rk[round]);
        // InvMixColumns
        for c in (0..16).step_by(4) {
            let (a0, a1, a2, a3) = (s[c], s[c + 1], s[c + 2], s[c + 3]);
            s[c] = gf_mul(a0, 14) ^ gf_mul(a1, 11) ^ gf_mul(a2, 13) ^ gf_mul(a3, 9);
            s[c + 1] = gf_mul(a0, 9) ^ gf_mul(a1, 14) ^ gf_mul(a2, 11) ^ gf_mul(a3, 13);
            s[c + 2] = gf_mul(a0, 13) ^ gf_mul(a1, 9) ^ gf_mul(a2, 14) ^ gf_mul(a3, 11);
            s[c + 3] = gf_mul(a0, 11) ^ gf_mul(a1, 13) ^ gf_mul(a2, 9) ^ gf_mul(a3, 14);
        }
    }
    s = [
        s[0], s[13], s[10], s[7],
        s[4], s[1], s[14], s[11],
        s[8], s[5], s[2], s[15],
        s[12], s[9], s[6], s[3],
    ];
    for b in &mut s {
        *b = INV_SBOX[*b as usize];
    }
    add_round_key(&mut s, &rk[0]);
    s
}

// --- RFC 1321 MD5 (for SafetyKeyDeal type-1 derivation) ---

const MD5_S: [u32; 64] = [
    7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
    5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
    4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
    6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
];

const MD5_K: [u32; 64] = [
    0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
    0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
    0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
    0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
    0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
    0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
    0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
    0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391,
];

pub fn md5_digest(input: &[u8]) -> [u8; 16] {
    let mut msg = input.to_vec();
    let bit_len = (input.len() as u64).wrapping_mul(8);
    msg.push(0x80);
    while (msg.len() % 64) != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_le_bytes());

    let (mut a0, mut b0, mut c0, mut d0): (u32, u32, u32, u32) =
        (0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476);

    for chunk in msg.chunks_exact(64) {
        let mut m = [0u32; 16];
        for (i, word) in m.iter_mut().enumerate() {
            let off = i * 4;
            *word = u32::from_le_bytes([chunk[off], chunk[off + 1], chunk[off + 2], chunk[off + 3]]);
        }
        let (mut a, mut b, mut c, mut d) = (a0, b0, c0, d0);
        for i in 0..64 {
            let (f, g) = match i {
                0..=15 => ((b & c) | ((!b) & d), i),
                16..=31 => ((d & b) | ((!d) & c), (5 * i + 1) % 16),
                32..=47 => (b ^ c ^ d, (3 * i + 5) % 16),
                _ => (c ^ (b | (!d)), (7 * i) % 16),
            };
            let sum = a.wrapping_add(f).wrapping_add(MD5_K[i]).wrapping_add(m[g]);
            a = d;
            d = c;
            c = b;
            b = b.wrapping_add(sum.rotate_left(MD5_S[i]));
        }
        a0 = a0.wrapping_add(a);
        b0 = b0.wrapping_add(b);
        c0 = c0.wrapping_add(c);
        d0 = d0.wrapping_add(d);
    }

    let mut out = [0u8; 16];
    out[0..4].copy_from_slice(&a0.to_le_bytes());
    out[4..8].copy_from_slice(&b0.to_le_bytes());
    out[8..12].copy_from_slice(&c0.to_le_bytes());
    out[12..16].copy_from_slice(&d0.to_le_bytes());
    out
}

pub fn md5_hex_lower(input: &[u8]) -> [u8; 32] {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let digest = md5_digest(input);
    let mut out = [0u8; 32];
    for (i, &b) in digest.iter().enumerate() {
        out[i * 2] = HEX[(b >> 4) as usize];
        out[i * 2 + 1] = HEX[(b & 0x0F) as usize];
    }
    out
}

/// Verified type-1 SafetyKeyDeal derivation matching `MiPlaySafetyKeyDerivation.DeriveType1`.
pub fn derive_type1_key(string_a: &str, value_a: u16, string_b: &str, value_b: u16) -> String {
    let source = format!("{}{}{}{}", string_a, value_a, string_b, value_b);
    let mut transformed = source.into_bytes();
    for b in &mut transformed {
        if *b >= b'0' && *b <= b'9' {
            *b = b'a' + (*b - b'0');
        }
    }
    let hex = md5_hex_lower(&transformed);
    String::from_utf8(hex.to_vec()).unwrap()
}

/// Selects half of `auth_key` matching `MiPlaySafetyKeyDerivation.SelectDerivedAesMaterial`.
pub fn select_derived_aes_material(auth_key: &str, material_type: u32) -> Result<&str, &'static str> {
    let half = auth_key.len() / 2;
    match material_type {
        1 => Ok(&auth_key[..half]),
        2 => Ok(&auth_key[half..half * 2]),
        _ => Err("only material types 1 and 2 derive from authKey"),
    }
}

/// Native wire integrity value = `ReverseEndianness(CRC-32/MPEG-2(ciphertext))`
/// written big-endian at bytes `[5..9]`.
#[inline]
pub fn native_wire_integrity(ciphertext: &[u8]) -> u32 {
    mpeg_crc32(ciphertext).swap_bytes()
}

/// Stateful version-1 SafetyDataDeal AES-128-CBC session cipher with separate
/// encrypt/decrypt IV chains and atomic decrypt IV advancement.
pub struct SafetyDataSessionCipher {
    key: [u8; AES_BLOCK_LEN],
    encrypt_iv: [u8; AES_BLOCK_LEN],
    decrypt_iv: [u8; AES_BLOCK_LEN],
}

impl SafetyDataSessionCipher {
    pub fn new(
        key: [u8; AES_BLOCK_LEN],
        encrypt_iv: [u8; AES_BLOCK_LEN],
        decrypt_iv: [u8; AES_BLOCK_LEN],
    ) -> Self {
        Self { key, encrypt_iv, decrypt_iv }
    }

    pub fn encrypt_v1(&mut self, plaintext: &[u8]) -> Vec<u8> {
        let pad_len = AES_BLOCK_LEN - (plaintext.len() % AES_BLOCK_LEN);
        let mut padded = Vec::with_capacity(plaintext.len() + pad_len);
        padded.extend_from_slice(plaintext);
        padded.resize(plaintext.len() + pad_len, 0u8);

        let mut ciphertext = Vec::with_capacity(padded.len());
        let mut iv = self.encrypt_iv;
        for chunk in padded.chunks_exact(AES_BLOCK_LEN) {
            let mut blk = [0u8; AES_BLOCK_LEN];
            for i in 0..AES_BLOCK_LEN {
                blk[i] = chunk[i] ^ iv[i];
            }
            let enc = aes128_encrypt_block(&self.key, &blk);
            ciphertext.extend_from_slice(&enc);
            iv = enc;
        }
        self.encrypt_iv = iv;

        let crc = native_wire_integrity(&ciphertext);
        let mut out = Vec::with_capacity(VERSION1_HEADER_LEN + ciphertext.len());
        out.extend_from_slice(&VERSION1_HEADER_LEN_MINUS_TWO.to_be_bytes());
        out.push(VERSION1);
        out.push(VERSION1_FLAGS);
        out.push(pad_len as u8);
        out.extend_from_slice(&crc.to_be_bytes());
        out.extend_from_slice(&ciphertext);
        out
    }

    pub fn decrypt_v1(&mut self, data: &[u8]) -> Result<Vec<u8>, &'static str> {
        if data.len() < VERSION1_HEADER_LEN {
            return Err("container too short");
        }
        let header_len = u16::from_be_bytes([data[0], data[1]]) as usize + 2;
        if header_len != VERSION1_HEADER_LEN || data[2] != VERSION1 || data[3] != VERSION1_FLAGS {
            return Err("invalid SafetyData v1 header");
        }
        let pad_len = data[4] as usize;
        if !(1..=AES_BLOCK_LEN).contains(&pad_len) {
            return Err("invalid padding length");
        }
        let ciphertext = &data[VERSION1_HEADER_LEN..];
        if ciphertext.is_empty() || (ciphertext.len() % AES_BLOCK_LEN) != 0 {
            return Err("invalid ciphertext length");
        }
        let expected_crc = u32::from_be_bytes([data[5], data[6], data[7], data[8]]);
        if native_wire_integrity(ciphertext) != expected_crc {
            return Err("CRC mismatch");
        }

        // Candidate IV keeps decrypt_iv intact if padding check fails.
        let mut candidate_iv = self.decrypt_iv;
        let mut padded = Vec::with_capacity(ciphertext.len());
        for chunk in ciphertext.chunks_exact(AES_BLOCK_LEN) {
            let blk: [u8; AES_BLOCK_LEN] = chunk.try_into().unwrap();
            let dec = aes128_decrypt_block(&self.key, &blk);
            for i in 0..AES_BLOCK_LEN {
                padded.push(dec[i] ^ candidate_iv[i]);
            }
            candidate_iv = blk;
        }
        if pad_len > padded.len() || padded[padded.len() - pad_len..].iter().any(|&b| b != 0) {
            return Err("non-zero padding");
        }
        padded.truncate(padded.len() - pad_len);
        self.decrypt_iv = candidate_iv;
        Ok(padded)
    }
}

// --- Pure-`std` SHA-1, SHA-256 (FIPS 180-4) and HMAC (RFC 2104) ---

pub fn to_lower_hex(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut out = String::with_capacity(bytes.len() * 2);
    for &b in bytes {
        out.push(HEX[(b >> 4) as usize] as char);
        out.push(HEX[(b & 0x0F) as usize] as char);
    }
    out
}

pub fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff = 0u8;
    for i in 0..a.len() {
        diff |= a[i] ^ b[i];
    }
    diff == 0
}

pub fn sha1_digest(input: &[u8]) -> [u8; 20] {
    let mut msg = input.to_vec();
    let bit_len = (input.len() as u64).wrapping_mul(8);
    msg.push(0x80);
    while (msg.len() % 64) != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_be_bytes());

    let (mut h0, mut h1, mut h2, mut h3, mut h4): (u32, u32, u32, u32, u32) = (
        0x6745_2301,
        0xEFCD_AB89,
        0x98BA_DCFE,
        0x1032_5476,
        0xC3D2_E1F0,
    );

    for chunk in msg.chunks_exact(64) {
        let mut w = [0u32; 80];
        for (i, word) in w[..16].iter_mut().enumerate() {
            let off = i * 4;
            *word = u32::from_be_bytes([chunk[off], chunk[off + 1], chunk[off + 2], chunk[off + 3]]);
        }
        for i in 16..80 {
            w[i] = (w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16]).rotate_left(1);
        }

        let (mut a, mut b, mut c, mut d, mut e) = (h0, h1, h2, h3, h4);
        for (i, &wi) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | ((!b) & d), 0x5A82_7999u32),
                20..=39 => (b ^ c ^ d, 0x6ED9_EBA1u32),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8F1B_BCDCu32),
                _ => (b ^ c ^ d, 0xCA62_C1D6u32),
            };
            let temp = a
                .rotate_left(5)
                .wrapping_add(f)
                .wrapping_add(e)
                .wrapping_add(k)
                .wrapping_add(wi);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = temp;
        }

        h0 = h0.wrapping_add(a);
        h1 = h1.wrapping_add(b);
        h2 = h2.wrapping_add(c);
        h3 = h3.wrapping_add(d);
        h4 = h4.wrapping_add(e);
    }

    let mut out = [0u8; 20];
    out[0..4].copy_from_slice(&h0.to_be_bytes());
    out[4..8].copy_from_slice(&h1.to_be_bytes());
    out[8..12].copy_from_slice(&h2.to_be_bytes());
    out[12..16].copy_from_slice(&h3.to_be_bytes());
    out[16..20].copy_from_slice(&h4.to_be_bytes());
    out
}

const SHA256_K: [u32; 64] = [
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
];

pub fn sha256_digest(input: &[u8]) -> [u8; 32] {
    let mut msg = input.to_vec();
    let bit_len = (input.len() as u64).wrapping_mul(8);
    msg.push(0x80);
    while (msg.len() % 64) != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_be_bytes());

    let mut h: [u32; 8] = [
        0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
        0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
    ];

    for chunk in msg.chunks_exact(64) {
        let mut w = [0u32; 64];
        for (i, word) in w[..16].iter_mut().enumerate() {
            let off = i * 4;
            *word = u32::from_be_bytes([chunk[off], chunk[off + 1], chunk[off + 2], chunk[off + 3]]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16].wrapping_add(s0).wrapping_add(w[i - 7]).wrapping_add(s1);
        }

        let (mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut hh) =
            (h[0], h[1], h[2], h[3], h[4], h[5], h[6], h[7]);
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ ((!e) & g);
            let t1 = hh.wrapping_add(s1).wrapping_add(ch).wrapping_add(SHA256_K[i]).wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let t2 = s0.wrapping_add(maj);

            hh = g;
            g = f;
            f = e;
            e = d.wrapping_add(t1);
            d = c;
            c = b;
            b = a;
            a = t1.wrapping_add(t2);
        }

        h[0] = h[0].wrapping_add(a);
        h[1] = h[1].wrapping_add(b);
        h[2] = h[2].wrapping_add(c);
        h[3] = h[3].wrapping_add(d);
        h[4] = h[4].wrapping_add(e);
        h[5] = h[5].wrapping_add(f);
        h[6] = h[6].wrapping_add(g);
        h[7] = h[7].wrapping_add(hh);
    }

    let mut out = [0u8; 32];
    for (i, &word) in h.iter().enumerate() {
        out[i * 4..i * 4 + 4].copy_from_slice(&word.to_be_bytes());
    }
    out
}

fn hmac_block64<const D: usize, F: Fn(&[u8]) -> [u8; D]>(key: &[u8], msg: &[u8], hash: F) -> [u8; D] {
    let mut k_block = [0u8; 64];
    if key.len() > 64 {
        let kh = hash(key);
        k_block[..D].copy_from_slice(&kh);
    } else {
        k_block[..key.len()].copy_from_slice(key);
    }
    let mut inner = Vec::with_capacity(64 + msg.len());
    for &b in &k_block {
        inner.push(b ^ 0x36);
    }
    inner.extend_from_slice(msg);
    let inner_hash = hash(&inner);

    let mut outer = Vec::with_capacity(64 + D);
    for &b in &k_block {
        outer.push(b ^ 0x5C);
    }
    outer.extend_from_slice(&inner_hash);
    hash(&outer)
}

pub fn hmac_md5(key: &[u8], msg: &[u8]) -> [u8; 16] {
    hmac_block64(key, msg, md5_digest)
}

pub fn hmac_sha1(key: &[u8], msg: &[u8]) -> [u8; 20] {
    hmac_block64(key, msg, sha1_digest)
}

pub fn hmac_sha256(key: &[u8], msg: &[u8]) -> [u8; 32] {
    hmac_block64(key, msg, sha256_digest)
}

#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SafetyHashAlgorithm {
    Md5 = 1,
    Sha1 = 2,
    Sha256 = 4,
}

impl SafetyHashAlgorithm {
    pub fn from_u32(value: u32) -> Option<Self> {
        match value {
            1 => Some(Self::Md5),
            2 => Some(Self::Sha1),
            4 => Some(Self::Sha256),
            _ => None,
        }
    }
}

pub fn compute_safety_hmac_hex(message: &str, key: &str, algorithm: SafetyHashAlgorithm) -> String {
    match algorithm {
        SafetyHashAlgorithm::Md5 => to_lower_hex(&hmac_md5(key.as_bytes(), message.as_bytes())),
        SafetyHashAlgorithm::Sha1 => to_lower_hex(&hmac_sha1(key.as_bytes(), message.as_bytes())),
        SafetyHashAlgorithm::Sha256 => to_lower_hex(&hmac_sha256(key.as_bytes(), message.as_bytes())),
    }
}

// --- OPack SafetyEnvelope, SafetyInfo (0x1400/0x1401), SafetyAuth (0x1402/0x1403) ---

pub const SAFETY_VALUE_TYPE: u8 = 30;
const CMD_TAG: &[u8] = b"cmd";
const ACK_TAG: &[u8] = b"ack";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SafetyEnvelope {
    pub is_ack: bool,
    pub value_type: u8,
    pub payload: Vec<u8>,
}

impl SafetyEnvelope {
    pub fn encode(is_ack: bool, value_type: u8, payload: &[u8]) -> Result<Vec<u8>, &'static str> {
        if value_type != SAFETY_VALUE_TYPE {
            return Err("unsupported SafetyAuth OPack value type");
        }
        if payload.len() > crate::control::MAX_PAYLOAD_LEN {
            return Err("safety envelope payload exceeds maximum length");
        }
        let tag = if is_ack { ACK_TAG } else { CMD_TAG };
        let mut out = Vec::with_capacity(1 + tag.len() + 1 + 4 + payload.len());
        out.push(tag.len() as u8);
        out.extend_from_slice(tag);
        out.push(value_type);
        out.extend_from_slice(&(payload.len() as u32).to_be_bytes());
        out.extend_from_slice(payload);
        Ok(out)
    }

    pub fn try_decode(data: &[u8]) -> Option<(Self, usize)> {
        if data.is_empty() {
            return None;
        }
        let tag_len = data[0] as usize;
        let header_len = 1usize.checked_add(tag_len)?.checked_add(5)?;
        if data.len() < header_len {
            return None;
        }
        let tag = &data[1..1 + tag_len];
        let is_ack = if tag == ACK_TAG {
            true
        } else if tag == CMD_TAG {
            false
        } else {
            return None;
        };
        let value_type = data[1 + tag_len];
        if value_type != SAFETY_VALUE_TYPE {
            return None;
        }
        let len_off = 2 + tag_len;
        let payload_len = u32::from_be_bytes([
            data[len_off],
            data[len_off + 1],
            data[len_off + 2],
            data[len_off + 3],
        ]) as usize;
        if payload_len > crate::control::MAX_PAYLOAD_LEN {
            return None;
        }
        let total = header_len.checked_add(payload_len)?;
        if data.len() < total {
            return None;
        }
        Some((
            Self {
                is_ack,
                value_type,
                payload: data[header_len..total].to_vec(),
            },
            total,
        ))
    }
}

fn parse_json_string_object(payload: &[u8]) -> Option<Vec<(String, String)>> {
    let text = std::str::from_utf8(payload).ok()?;
    let bytes = text.as_bytes();
    let mut i = 0usize;
    let skip_ws = |idx: &mut usize| {
        while *idx < bytes.len() && bytes[*idx].is_ascii_whitespace() {
            *idx += 1;
        }
    };
    let read_str = |idx: &mut usize| -> Option<String> {
        if *idx >= bytes.len() || bytes[*idx] != b'"' {
            return None;
        }
        *idx += 1;
        let mut s = String::new();
        while *idx < bytes.len() {
            let b = bytes[*idx];
            if b == b'"' {
                *idx += 1;
                return Some(s);
            }
            if b == b'\\' {
                *idx += 1;
                if *idx >= bytes.len() {
                    return None;
                }
                match bytes[*idx] {
                    b'"' => s.push('"'),
                    b'\\' => s.push('\\'),
                    b'/' => s.push('/'),
                    b'n' => s.push('\n'),
                    b'r' => s.push('\r'),
                    b't' => s.push('\t'),
                    _ => return None,
                }
                *idx += 1;
            } else {
                let ch = text[*idx..].chars().next()?;
                s.push(ch);
                *idx += ch.len_utf8();
            }
        }
        None
    };

    skip_ws(&mut i);
    if i >= bytes.len() || bytes[i] != b'{' {
        return None;
    }
    i += 1;
    skip_ws(&mut i);
    let mut pairs = Vec::new();
    if i < bytes.len() && bytes[i] == b'}' {
        i += 1;
        skip_ws(&mut i);
        return if i == bytes.len() { Some(pairs) } else { None };
    }
    loop {
        skip_ws(&mut i);
        let key = read_str(&mut i)?;
        skip_ws(&mut i);
        if i >= bytes.len() || bytes[i] != b':' {
            return None;
        }
        i += 1;
        skip_ws(&mut i);
        let val = read_str(&mut i)?;
        pairs.push((key, val));
        skip_ws(&mut i);
        if i >= bytes.len() {
            return None;
        }
        if bytes[i] == b'}' {
            i += 1;
            skip_ws(&mut i);
            return if i == bytes.len() { Some(pairs) } else { None };
        }
        if bytes[i] != b',' {
            return None;
        }
        i += 1;
    }
}

fn json_escape_simple(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c => out.push(c),
        }
    }
    out
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SafetyInfoOffer {
    pub auth_key_types: u32,
    pub auth_algorithm_types: u32,
    pub integrity_types: u32,
    pub aes_key_types: u32,
    pub aes_iv_types: u32,
}

impl SafetyInfoOffer {
    pub const NATIVE_18_0_0_3: Self = Self {
        auth_key_types: 1,
        auth_algorithm_types: 7,
        integrity_types: 1,
        aes_key_types: 1,
        aes_iv_types: 3,
    };

    pub fn encode_json(&self) -> Vec<u8> {
        format!(
            "{{\"authKeyTypes\":\"{}\",\"authAlgorithmTypes\":\"{}\",\"integrityTypes\":\"{}\",\"aesKeyTypes\":\"{}\",\"aesIvTypes\":\"{}\"}}",
            self.auth_key_types,
            self.auth_algorithm_types,
            self.integrity_types,
            self.aes_key_types,
            self.aes_iv_types,
        )
        .into_bytes()
    }

    pub fn try_decode_json(payload: &[u8]) -> Option<Self> {
        let map = parse_json_string_object(payload)?;
        let req = |name: &str| -> Option<u32> {
            let v = map.iter().find(|(k, _)| k == name)?.1.parse::<u32>().ok()?;
            if v == 0 { None } else { Some(v) }
        };
        Some(Self {
            auth_key_types: req("authKeyTypes")?,
            auth_algorithm_types: req("authAlgorithmTypes")?,
            integrity_types: req("integrityTypes")?,
            aes_key_types: req("aesKeyTypes")?,
            aes_iv_types: req("aesIvTypes")?,
        })
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct SafetyInfoSelection {
    pub auth_key_type: Option<u32>,
    pub auth_algorithm_type: Option<u32>,
    pub integrity_type: Option<u32>,
    pub aes_key_type: Option<u32>,
    pub aes_iv_type: Option<u32>,
}

impl SafetyInfoSelection {
    pub fn is_valid(&self) -> bool {
        if self.auth_key_type.is_some() != self.auth_algorithm_type.is_some() {
            return false;
        }
        if self.aes_key_type.is_some() != self.aes_iv_type.is_some() {
            return false;
        }
        !matches!(self.auth_key_type, Some(0))
            && !matches!(self.auth_algorithm_type, Some(0))
            && !matches!(self.integrity_type, Some(0))
            && !matches!(self.aes_key_type, Some(0))
            && !matches!(self.aes_iv_type, Some(0))
    }

    pub fn encode_json(&self) -> Result<Vec<u8>, &'static str> {
        if !self.is_valid() {
            return Err("invalid SafetyInfoSelection");
        }
        let mut out = String::from("{\"result\":\"0\"");
        let push_opt = |buf: &mut String, k: &str, v: Option<u32>| {
            if let Some(n) = v {
                buf.push_str(&format!(",\"{}\":\"{}\"", k, n));
            }
        };
        push_opt(&mut out, "authKeyType", self.auth_key_type);
        push_opt(&mut out, "authAlgorithmType", self.auth_algorithm_type);
        push_opt(&mut out, "integrityType", self.integrity_type);
        push_opt(&mut out, "aesKeyType", self.aes_key_type);
        push_opt(&mut out, "aesIvType", self.aes_iv_type);
        out.push('}');
        Ok(out.into_bytes())
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SafetyInfoAck {
    pub result: String,
    pub selection: SafetyInfoSelection,
}

impl SafetyInfoAck {
    pub fn encode_json(&self) -> Result<Vec<u8>, &'static str> {
        if self.result.is_empty() || !self.selection.is_valid() {
            return Err("invalid SafetyInfoAck");
        }
        let mut out = format!("{{\"result\":\"{}\"", json_escape_simple(&self.result));
        let push_opt = |buf: &mut String, k: &str, v: Option<u32>| {
            if let Some(n) = v {
                buf.push_str(&format!(",\"{}\":\"{}\"", k, n));
            }
        };
        push_opt(&mut out, "authKeyType", self.selection.auth_key_type);
        push_opt(&mut out, "authAlgorithmType", self.selection.auth_algorithm_type);
        push_opt(&mut out, "integrityType", self.selection.integrity_type);
        push_opt(&mut out, "aesKeyType", self.selection.aes_key_type);
        push_opt(&mut out, "aesIvType", self.selection.aes_iv_type);
        out.push('}');
        Ok(out.into_bytes())
    }

    pub fn try_decode_json(payload: &[u8]) -> Option<Self> {
        let map = parse_json_string_object(payload)?;
        let result = map.iter().find(|(k, _)| k == "result")?.1.clone();
        if result.is_empty() {
            return None;
        }
        let opt = |name: &str| -> Result<Option<u32>, ()> {
            match map.iter().find(|(k, _)| k == name) {
                None => Ok(None),
                Some((_, v)) => v.parse::<u32>().map(Some).map_err(|_| ()),
            }
        };
        let selection = SafetyInfoSelection {
            auth_key_type: opt("authKeyType").ok()?,
            auth_algorithm_type: opt("authAlgorithmType").ok()?,
            integrity_type: opt("integrityType").ok()?,
            aes_key_type: opt("aesKeyType").ok()?,
            aes_iv_type: opt("aesIvType").ok()?,
        };
        if !selection.is_valid() {
            return None;
        }
        Some(Self { result, selection })
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SafetyAuthChallenge {
    pub auth_message: String,
}

impl SafetyAuthChallenge {
    pub fn create(timestamp_us: u64) -> Self {
        let ts = timestamp_us.to_string();
        let hex = md5_hex_lower(ts.as_bytes());
        Self { auth_message: String::from_utf8(hex.to_vec()).unwrap() }
    }

    pub fn encode_json(&self) -> Result<Vec<u8>, &'static str> {
        if self.auth_message.is_empty() {
            return Err("authMsg must not be empty");
        }
        Ok(format!("{{\"authMsg\":\"{}\"}}", json_escape_simple(&self.auth_message)).into_bytes())
    }

    pub fn try_decode_json(payload: &[u8]) -> Option<Self> {
        let map = parse_json_string_object(payload)?;
        let msg = map.iter().find(|(k, _)| k == "authMsg")?.1.clone();
        if msg.is_empty() { None } else { Some(Self { auth_message: msg }) }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SafetyAuthAck {
    pub result: String,
    pub auth_message_ack: String,
}

impl SafetyAuthAck {
    pub fn create(peer_auth_message: &str, auth_key: &str, algorithm: SafetyHashAlgorithm) -> Self {
        Self {
            result: "1".to_string(),
            auth_message_ack: compute_safety_hmac_hex(peer_auth_message, auth_key, algorithm),
        }
    }

    pub fn verify(&self, local_auth_message: &str, auth_key: &str, algorithm: SafetyHashAlgorithm) -> bool {
        if local_auth_message.is_empty() || auth_key.is_empty() {
            return false;
        }
        let expected = compute_safety_hmac_hex(local_auth_message, auth_key, algorithm);
        constant_time_eq(expected.as_bytes(), self.auth_message_ack.as_bytes())
    }

    pub fn encode_json(&self) -> Result<Vec<u8>, &'static str> {
        if self.auth_message_ack.is_empty() || (self.result != "0" && self.result != "1") {
            return Err("invalid SafetyAuthAck");
        }
        Ok(format!(
            "{{\"result\":\"{}\",\"authMsgAck\":\"{}\"}}",
            self.result,
            json_escape_simple(&self.auth_message_ack),
        )
        .into_bytes())
    }

    pub fn try_decode_json(payload: &[u8]) -> Option<Self> {
        let map = parse_json_string_object(payload)?;
        let result = map.iter().find(|(k, _)| k == "result")?.1.clone();
        if result != "0" && result != "1" {
            return None;
        }
        let ack = map.iter().find(|(k, _)| k == "authMsgAck")?.1.clone();
        if ack.is_empty() {
            return None;
        }
        Some(Self { result, auth_message_ack: ack })
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SafetyCommandFrame {
    pub command: u16,
    pub sequence: u16,
    pub is_ack: bool,
    pub json_payload: Vec<u8>,
}

impl SafetyCommandFrame {
    fn is_safety_cmd(cmd: u16) -> bool {
        matches!(cmd, 0x1400 | 0x1401 | 0x1402 | 0x1403)
    }

    fn is_ack_cmd(cmd: u16) -> bool {
        matches!(cmd, 0x1401 | 0x1403)
    }

    pub fn encode(command: u16, sequence: u16, json_payload: &[u8]) -> Result<Vec<u8>, &'static str> {
        if !Self::is_safety_cmd(command) {
            return Err("unknown MiPlay safety command");
        }
        let env = SafetyEnvelope::encode(Self::is_ack_cmd(command), SAFETY_VALUE_TYPE, json_payload)?;
        crate::control::CommandFrame::encode(command, sequence, &env)
    }

    pub fn try_decode(data: &[u8]) -> Option<(Self, usize)> {
        let (frame, consumed) = crate::control::CommandFrame::try_decode(data)?;
        if !Self::is_safety_cmd(frame.command) {
            return None;
        }
        let (env, env_consumed) = SafetyEnvelope::try_decode(&frame.payload)?;
        if env_consumed != frame.payload.len() || env.is_ack != Self::is_ack_cmd(frame.command) {
            return None;
        }
        Some((
            Self {
                command: frame.command,
                sequence: frame.sequence,
                is_ack: env.is_ack,
                json_payload: env.payload,
            },
            consumed,
        ))
    }
}

/// Stateful per-direction AES-128-CBC cipher for audio access units matching
/// `MiPlayAudioAccessUnitCipher.cs`: complete 16-byte blocks are transformed with
/// rolling CBC IV; any tail shorter than 16 bytes stays in the clear.
pub struct AudioAccessUnitCipher {
    key: [u8; AES_BLOCK_LEN],
    next_iv: [u8; AES_BLOCK_LEN],
    encrypt_max_len: usize,
}

impl AudioAccessUnitCipher {
    pub fn new(key: [u8; AES_BLOCK_LEN], iv: [u8; AES_BLOCK_LEN]) -> Self {
        Self::with_max_len(key, iv, 0)
    }

    /// Creates an access-unit cipher with an optional per-AU byte cap (`wfd_content_SP_protection`
    /// 3rd parameter, e.g. `256`). When `encrypt_max_len > 0` and `input.len() >= encrypt_max_len`,
    /// only the first `encrypt_max_len & !15` bytes are AES-128-CBC encrypted; the rest stay clear.
    pub fn with_max_len(
        key: [u8; AES_BLOCK_LEN],
        initial_iv: [u8; AES_BLOCK_LEN],
        encrypt_max_len: usize,
    ) -> Self {
        Self { key, next_iv: initial_iv, encrypt_max_len }
    }

    #[inline]
    fn encrypted_prefix_len(&self, total_len: usize) -> usize {
        if self.encrypt_max_len > 0 && total_len >= self.encrypt_max_len {
            self.encrypt_max_len & !15
        } else {
            total_len & !15
        }
    }

    pub fn encrypt(&mut self, access_unit: &[u8]) -> ([u8; AES_BLOCK_LEN], Vec<u8>) {
        let starting_iv = self.next_iv;
        let mut out = access_unit.to_vec();
        let full_len = self.encrypted_prefix_len(out.len());
        if full_len == 0 {
            return (starting_iv, out);
        }
        let mut iv = self.next_iv;
        for chunk in out[..full_len].chunks_exact_mut(AES_BLOCK_LEN) {
            let mut blk = [0u8; AES_BLOCK_LEN];
            for i in 0..AES_BLOCK_LEN {
                blk[i] = chunk[i] ^ iv[i];
            }
            let enc = aes128_encrypt_block(&self.key, &blk);
            chunk.copy_from_slice(&enc);
            iv = enc;
        }
        self.next_iv = iv;
        (starting_iv, out)
    }

    pub fn decrypt(&mut self, encrypted_au: &[u8]) -> Vec<u8> {
        let mut out = encrypted_au.to_vec();
        let full_len = self.encrypted_prefix_len(out.len());
        if full_len == 0 {
            return out;
        }
        let mut iv = self.next_iv;
        for chunk in out[..full_len].chunks_exact_mut(AES_BLOCK_LEN) {
            let ct: [u8; AES_BLOCK_LEN] = (&*chunk).try_into().unwrap();
            let dec = aes128_decrypt_block(&self.key, &ct);
            for i in 0..AES_BLOCK_LEN {
                chunk[i] = dec[i] ^ iv[i];
            }
            iv = ct;
        }
        self.next_iv = iv;
        out
    }
}
