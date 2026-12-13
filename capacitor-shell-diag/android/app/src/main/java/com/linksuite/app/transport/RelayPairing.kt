package com.linksuite.app.transport

import android.os.Build
import android.util.Base64
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.nio.ByteBuffer
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Pairs through the Supabase Broadcast room when the PC can't be reached on the LAN (e.g. router client
 * isolation). The QR carries a random secret (rk); the room and every message derive from it, and the PC's
 * reply (which contains the permanent auth token) is AES-GCM encrypted under a key from rk, so Supabase
 * sees nothing usable. The PC still shows its normal Allow/Deny dialog.
 */
object RelayPairing {
    suspend fun pair(rk: String, code: String, lanHost: String): PairingResult {
        val signingKey = "pair:$rk"
        val rid = UUID.randomUUID().toString().replace("-", "").substring(0, 12)
        val client = SignalingClient("", signingKey)
        val result = CompletableDeferred<PairingResult>()
        try {
            val joined = client.open { kind, data ->
                if (data.optString("rid") != rid) return@open
                when (kind) {
                    "pair-no" -> result.complete(PairingResult.Rejected(data.optString("reason", "Rejected")))
                    "pair-ok" -> try {
                        val plain = decrypt(signingKey, rid, data.getString("enc"))
                        val o = JSONObject(String(plain, Charsets.UTF_8))
                        result.complete(
                            PairingResult.Success(
                                deviceId = o.getString("deviceId"),
                                certFingerprint = o.optString("certFp", ""),
                                authToken = o.optString("authToken", ""),
                                host = lanHost
                            )
                        )
                    } catch (e: Exception) {
                        result.complete(PairingResult.Rejected("Couldn't read the PC's reply (${e.javaClass.simpleName})."))
                    }
                }
            }
            if (!joined) return PairingResult.Rejected("Couldn't reach the Supabase relay - is the phone online?")
            client.send("pair-req", JSONObject().put("rid", rid).put("code", code).put("deviceName", Build.MODEL ?: "Android device"))
            // the PC waits up to 2 minutes for the user to click Allow
            return withTimeoutOrNull(150_000) { result.await() }
                ?: PairingResult.Rejected("Couldn't reach the PC through the relay. Check the PC is online, LinkSuite is running and the QR code is current.")
        } finally {
            client.close()
        }
    }

    private fun decrypt(signingKey: String, rid: String, b64: String): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(ByteArray(32), "HmacSHA256"))
        val prk = mac.doFinal(signingKey.toByteArray(Charsets.UTF_8))
        mac.init(SecretKeySpec(prk, "HmacSHA256"))
        mac.update("linksuite-relay-v1|$rid".toByteArray(Charsets.UTF_8))
        mac.update(1.toByte())
        val key = mac.doFinal()
        val nonce = ByteBuffer.allocate(12).put(2.toByte()).putLong(1L).array()
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
        c.updateAAD(rid.toByteArray(Charsets.UTF_8))
        return c.doFinal(Base64.decode(b64, Base64.DEFAULT))
    }
}
