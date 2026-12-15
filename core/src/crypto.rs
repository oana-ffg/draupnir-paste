use anyhow::{Result, ensure};
use base64::{Engine, engine::general_purpose::STANDARD};
use chacha20poly1305::{KeyInit, XChaCha20Poly1305, XNonce, aead::Aead};
use crypto_box::{PublicKey, SecretKey};
use rand::{RngCore, rngs::OsRng};
use serde_json::{Value, json};
use zeroize::Zeroizing;
pub fn b64(v: impl AsRef<[u8]>) -> String {
    STANDARD.encode(v)
}
pub fn decode(v: &str) -> Result<Vec<u8>> {
    STANDARD
        .decode(v)
        .map_err(|_| crate::coded("invalid", "invalid Base64"))
}
/// Decode a 32-byte key. The decoded bytes are wiped; callers holding a
/// private key keep the result in `Zeroizing`.
pub fn key(v: &str) -> Result<[u8; 32]> {
    let bytes = Zeroizing::new(decode(v)?);
    <[u8; 32]>::try_from(bytes.as_slice())
        .map_err(|_| crate::coded("invalid", "expected a 32-byte key"))
}
pub fn pair() -> Value {
    let sk = SecretKey::generate(&mut OsRng);
    json!({"privateKey":b64(sk.to_bytes()),"publicKey":b64(sk.public_key().as_bytes())})
}
pub fn encrypt(k: &[u8; 32], data: &[u8], context: &str) -> Result<Vec<u8>> {
    let mut nonce = [0u8; 24];
    OsRng.fill_bytes(&mut nonce);
    let mut result = nonce.to_vec();
    let cipher = XChaCha20Poly1305::new(k.into());
    result.extend(
        cipher
            .encrypt(
                XNonce::from_slice(&nonce),
                chacha20poly1305::aead::Payload {
                    msg: data,
                    aad: context.as_bytes(),
                },
            )
            .map_err(|_| anyhow::anyhow!("encryption failed"))?,
    );
    Ok(result)
}
pub fn decrypt(k: &[u8; 32], data: &[u8], context: &str) -> Result<Vec<u8>> {
    ensure!(data.len() >= 40, "truncated ciphertext");
    XChaCha20Poly1305::new(k.into())
        .decrypt(
            XNonce::from_slice(&data[..24]),
            chacha20poly1305::aead::Payload {
                msg: &data[24..],
                aad: context.as_bytes(),
            },
        )
        .map_err(|_| anyhow::anyhow!("authentication failed"))
}
pub fn seal(public: [u8; 32], data: &[u8]) -> Result<Vec<u8>> {
    PublicKey::from(public)
        .seal(&mut OsRng, data)
        .map_err(|_| anyhow::anyhow!("vault encryption failed"))
}
pub fn unseal(private: &SecretKey, data: &[u8]) -> Result<Zeroizing<Vec<u8>>> {
    ensure!(data.len() >= 48, "truncated vault box");
    private
        .unseal(data)
        .map(Zeroizing::new)
        .map_err(|_| anyhow::anyhow!("vault key rejected"))
}
