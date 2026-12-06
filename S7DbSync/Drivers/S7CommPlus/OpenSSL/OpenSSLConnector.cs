#region License
/******************************************************************************
 * S7CommPlusDriver - BouncyCastle.Cryptography 2.x Managed TLS 1.3 Adapter
 *
 * Adapted from S7CommPlusDriver (LGPL-3.0) by Thomas Wiens.
 * Replaces native OpenSSL P/Invoke with pure managed BouncyCastle TLS 1.3.
 *****************************************************************************/
#endregion

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using BcProtocolVersion = Org.BouncyCastle.Tls.ProtocolVersion;

namespace OpenSsl
{
    /// <summary>
    /// Pure managed TLS 1.3 non-blocking connector backed by BouncyCastle.Cryptography 2.x.
    /// Provides TLS_AES_256_GCM_SHA384 / TLS_AES_128_GCM_SHA256 over ISO-on-TCP and
    /// RFC 8446 keying material export ("EXPERIMENTAL_OMS") for S7CommPlus Legitimation.
    /// </summary>
    public class OpenSSLConnector : IDisposable
    {
        public interface IConnectorCallback
        {
            void WriteData(byte[] pData, int dataLength);
            void OnDataAvailable();
        }

        private sealed class S7TlsAuthentication : TlsAuthentication
        {
            public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                // PLC uses self-signed TIA Portal device certificate; accept for local OT link.
            }

            public TlsCredentials GetClientCredentials(CertificateRequest certificateRequest)
            {
                return null;
            }
        }

        private sealed class S7TlsClient : DefaultTlsClient
        {
            private static readonly int[] S7CipherSuites =
            {
                CipherSuite.TLS_AES_256_GCM_SHA384,
                CipherSuite.TLS_AES_128_GCM_SHA256
            };

            public volatile bool HandshakeComplete;

            public S7TlsClient()
                : base(new BcTlsCrypto(new SecureRandom()))
            {
            }

            protected override BcProtocolVersion[] GetSupportedVersions()
            {
                return BcProtocolVersion.TLSv13.Only();
            }

            protected override int[] GetSupportedCipherSuites()
            {
                return S7CipherSuites;
            }

            public override TlsAuthentication GetAuthentication()
            {
                return new S7TlsAuthentication();
            }

            public override void NotifyHandshakeComplete()
            {
                base.NotifyHandshakeComplete();
                HandshakeComplete = true;
            }

            public byte[] ExportOmsExporterSecret()
            {
                if (m_context == null || !HandshakeComplete)
                {
                    return null;
                }
                return m_context.ExportKeyingMaterial("EXPERIMENTAL_OMS", null, 32);
            }
        }

        private readonly object m_sync = new object();
        private readonly IConnectorCallback m_dataSink;
        private readonly TlsClientProtocol m_protocol;
        private readonly S7TlsClient m_tlsClient;
        private readonly Queue<byte[]> m_pendingWrites = new Queue<byte[]>();
        private byte[] m_decryptedBuf = new byte[16384];
        private int m_bytesAvailable;
        private bool m_disposed;

        public OpenSSLConnector(IConnectorCallback dataSink)
        {
            m_dataSink = dataSink ?? throw new ArgumentNullException(nameof(dataSink));
            m_protocol = new TlsClientProtocol();
            m_tlsClient = new S7TlsClient();
        }

        public bool IsHandshakeComplete => m_tlsClient.HandshakeComplete;

        public void ExpectConnect()
        {
            List<byte[]> toSend;
            lock (m_sync)
            {
                if (m_disposed) return;
                m_protocol.Connect(m_tlsClient);
                toSend = DrainEncryptedOutputLocked();
            }
            SendChunks(toSend);
        }

        public void Write(byte[] pData, int dataLen)
        {
            if (pData == null || dataLen <= 0) return;

            List<byte[]> toSend;
            lock (m_sync)
            {
                if (m_disposed) return;
                byte[] copy = new byte[dataLen];
                Buffer.BlockCopy(pData, 0, copy, 0, dataLen);

                if (!m_tlsClient.HandshakeComplete)
                {
                    m_pendingWrites.Enqueue(copy);
                }
                else
                {
                    m_protocol.WriteApplicationData(copy, 0, copy.Length);
                }
                toSend = DrainEncryptedOutputLocked();
            }
            SendChunks(toSend);
        }

        public void ReadCompleted(byte[] pData, int dataLen)
        {
            if (pData == null || dataLen <= 0) return;

            List<byte[]> toSend;
            byte[] decryptedData = null;

            lock (m_sync)
            {
                if (m_disposed) return;

                try
                {
                    m_protocol.OfferInput(pData, 0, dataLen);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine("BouncyCastle TLS OfferInput error: " + ex.Message);
                    return;
                }

                // Flush handshake messages (e.g. Client Finished) first
                toSend = DrainEncryptedOutputLocked();

                // If handshake just finished, flush any queued application writes
                if (m_tlsClient.HandshakeComplete && m_pendingWrites.Count > 0)
                {
                    while (m_pendingWrites.Count > 0)
                    {
                        var pending = m_pendingWrites.Dequeue();
                        m_protocol.WriteApplicationData(pending, 0, pending.Length);
                    }
                    var appChunks = DrainEncryptedOutputLocked();
                    if (appChunks.Count > 0)
                    {
                        toSend.AddRange(appChunks);
                    }
                }

                int availIn = m_protocol.GetAvailableInputBytes();
                if (availIn > 0)
                {
                    decryptedData = new byte[availIn];
                    int read = m_protocol.ReadInput(decryptedData, 0, availIn);
                    if (read != availIn)
                    {
                        Array.Resize(ref decryptedData, read);
                    }
                }
            }

            SendChunks(toSend);

            if (decryptedData != null && decryptedData.Length > 0)
            {
                DeliverDecryptedData(decryptedData);
            }
        }

        private List<byte[]> DrainEncryptedOutputLocked()
        {
            var chunks = new List<byte[]>();
            int availOut = m_protocol.GetAvailableOutputBytes();
            while (availOut > 0)
            {
                // Keep each ISO-on-TCP frame within safe TPDU payload limit (<= 1000 bytes)
                int chunkLen = Math.Min(availOut, 1000);
                byte[] outBuf = new byte[chunkLen];
                int read = m_protocol.ReadOutput(outBuf, 0, chunkLen);
                if (read <= 0) break;
                if (read != chunkLen)
                {
                    Array.Resize(ref outBuf, read);
                }
                chunks.Add(outBuf);
                availOut = m_protocol.GetAvailableOutputBytes();
            }
            return chunks;
        }

        private void SendChunks(List<byte[]> chunks)
        {
            if (chunks == null) return;
            foreach (var chunk in chunks)
            {
                m_dataSink.WriteData(chunk, chunk.Length);
            }
        }

        private void DeliverDecryptedData(byte[] data)
        {
            if (m_decryptedBuf.Length < data.Length)
            {
                m_decryptedBuf = new byte[data.Length];
            }
            Buffer.BlockCopy(data, 0, m_decryptedBuf, 0, data.Length);
            m_bytesAvailable = data.Length;

            while (m_bytesAvailable > 0)
            {
                int before = m_bytesAvailable;
                m_dataSink.OnDataAvailable();
                if (m_bytesAvailable == before)
                {
                    break;
                }
            }
        }

        public int Receive(ref byte[] pData, int dataLength)
        {
            int bytesRead = Math.Min(m_bytesAvailable, dataLength);
            Buffer.BlockCopy(m_decryptedBuf, 0, pData, 0, bytesRead);

            if (bytesRead != m_bytesAvailable)
            {
                Buffer.BlockCopy(m_decryptedBuf, bytesRead, m_decryptedBuf, 0, m_bytesAvailable - bytesRead);
            }

            m_bytesAvailable -= bytesRead;
            return bytesRead;
        }

        /// <summary>
        /// Create OMS exporter secret that is needed for the legitimation with the PLC.
        /// </summary>
        public byte[] getOMSExporterSecret()
        {
            lock (m_sync)
            {
                if (m_disposed) return null;
                return m_tlsClient.ExportOmsExporterSecret();
            }
        }

        public void Dispose()
        {
            lock (m_sync)
            {
                if (m_disposed) return;
                m_disposed = true;
                try
                {
                    m_protocol.Close();
                }
                catch
                {
                    // Ignore close errors during teardown
                }
            }
        }
    }
}
