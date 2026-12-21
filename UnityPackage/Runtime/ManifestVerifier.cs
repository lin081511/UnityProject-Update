using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace ProjectUpdate
{
    /// <summary>
    /// 清单验签结果。区分「验签失败」与「清单没带签名」两种情形，
    /// 因为滚动升级期要放行后者，而前者任何时候都不该被信任。
    /// </summary>
    public enum ManifestVerifyState
    {
        /// <summary>签名有效。</summary>
        Ok,
        /// <summary>清单里没有 sig 字段 —— 服务端未配置私钥或仍是旧版。</summary>
        MissingSignature,
        /// <summary>sigAlg 不是本客户端支持的算法。</summary>
        UnsupportedAlgorithm,
        /// <summary>签名与内容不符 —— 清单被篡改或公钥不对。</summary>
        BadSignature,
        /// <summary>验签过程本身出错（清单字段缺失、Base64 损坏等）。</summary>
        Error,
    }

    public struct ManifestVerifyResult
    {
        public ManifestVerifyState State;
        public string Message;

        public bool IsValid => State == ManifestVerifyState.Ok;
        public bool HasSignature => State != ManifestVerifyState.MissingSignature;

        public static ManifestVerifyResult Ok() => new ManifestVerifyResult
        {
            State = ManifestVerifyState.Ok,
            Message = "",
        };

        public static ManifestVerifyResult Fail(ManifestVerifyState state, string message)
            => new ManifestVerifyResult { State = state, Message = message };

        public override string ToString() => $"{State}: {Message}";
    }

    /// <summary>清单 RSA 签名验证器。无状态，线程安全（每次调用自建 RSA 实例）。</summary>
    public static class ManifestVerifier
    {
        /// <summary>与 server.py 的 SIGN_ALG 对应。</summary>
        public const string ExpectedAlgorithm = "rsa-sha256-pkcs1";

        /// <summary>
        /// 规范串首行，相当于协议的版本号。换签名格式时改这里，新旧客户端各行其道。
        /// </summary>
        private const string PayloadHeader = "unity-project-update-v1";

        private static string ModulusHex => UpdaterConfig.Modulus;
        private const string ExponentHex = "010001";

        public static ManifestVerifyResult Verify(VersionManifest manifest)
        {
            if (manifest == null)
                return ManifestVerifyResult.Fail(ManifestVerifyState.Error, "清单为空");

            if (string.IsNullOrEmpty(manifest.Sig))
                return ManifestVerifyResult.Fail(
                    ManifestVerifyState.MissingSignature, "清单未携带签名（服务端未启用签名）");

            if (!string.IsNullOrEmpty(manifest.SigAlg)
                && !string.Equals(manifest.SigAlg, ExpectedAlgorithm, StringComparison.Ordinal))
                return ManifestVerifyResult.Fail(
                    ManifestVerifyState.UnsupportedAlgorithm,
                    $"不支持的签名算法 {manifest.SigAlg}（本客户端仅支持 {ExpectedAlgorithm}）");

            byte[] signature;
            try
            {
                signature = Convert.FromBase64String(manifest.Sig);
            }
            catch (FormatException e)
            {
                return ManifestVerifyResult.Fail(
                    ManifestVerifyState.Error, "签名不是合法的 Base64：" + e.Message);
            }

            byte[] payload;
            try
            {
                payload = BuildCanonicalPayload(manifest);
            }
            catch (Exception e)
            {
                return ManifestVerifyResult.Fail(
                    ManifestVerifyState.Error, "构造待验签内容失败：" + e.Message);
            }

            // 在后台线程调用（ProbeAsync 里会 Task.Run），RSA 是纯托管实现，不碰 Unity API。
            try
            {
                using (var rsa = CreatePublicKey())
                {
                    // 服务端用 openssl dgst -sha256 -sign，等价于 PKCS#1 v1.5 + SHA-256。
                    // 签名长度必须等于密钥模长（2048 位 = 256 字节），否则 VerifyData 直接返回 false。
                    bool ok = rsa.VerifyData(
                        payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    return ok
                        ? ManifestVerifyResult.Ok()
                        : ManifestVerifyResult.Fail(
                            ManifestVerifyState.BadSignature,
                            "签名与清单内容不符（清单被篡改，或客户端公钥与服务端私钥不配对）");
                }
            }
            catch (Exception e)
            {
                return ManifestVerifyResult.Fail(
                    ManifestVerifyState.Error, "验签过程异常：" + e.Message);
            }
        }

        /// <summary>
        /// 按 server.py canonical_payload() 的同一规则重建待签字节。
        /// 分隔符、行序、字段名必须完全一致 —— 这是两端唯一的强耦合点。
        /// 公开是为了让 Editor 自检脚本能直接比对两端产出的字节，
        /// 不必先签一份坏清单才发现不一致。
        /// </summary>
        public static byte[] BuildCanonicalPayload(VersionManifest manifest)
        {
            if (manifest.Files == null)
                throw new InvalidOperationException("清单缺少 files 段");
            if (manifest.Chunking == null)
                throw new InvalidOperationException("清单缺少 chunking 段");

            // 文件摘要：按 path 排序后逐条 "path:size:sha256"，用 \n 连接，再整体 sha256。
            // Python 侧是 sorted(files, key=path)，.NET 的默认字符串序是逐字符 UTF-16 比较，
            // 路径都是 ASCII（包体内文件名不含中文），两者结果一致。
            var lines = new List<string>(manifest.Files.Length);
            var files = new List<ManifestFile>(manifest.Files);
            files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            for (int i = 0; i < files.Count; i++)
            {
                var f = files[i];
                lines.Add($"{f.Path}:{f.Size}:{f.Sha256}");
            }

            string filesDigest;
            using (var sha = SHA256.Create())
            {
                var joined = Encoding.UTF8.GetBytes(string.Join("\n", lines));
                filesDigest = ToHex(sha.ComputeHash(joined));
            }

            var ck = manifest.Chunking;
            // 注意：这里是 "\n".Join 的文本拼装，不是 JSON。整数字段用 InvariantCulture
            // 保证在任何区域设置下都输出不带千分位的纯数字。
            var text = string.Join("\n", new[]
            {
                PayloadHeader,
                "version:" + manifest.Version,
                "platform:" + manifest.Platform,
                "minUpdaterVersion:" + manifest.MinUpdaterVersion,
                "chunkSize:" + manifest.ChunkSize.ToString(CultureInfo.InvariantCulture),
                string.Format(CultureInfo.InvariantCulture, "chunking:{0}/{1}/{2}/{3}",
                    ck.Align, ck.MaskBits, ck.MinSize, ck.MaxSize),
                "files:" + filesDigest,
            });

            return Encoding.UTF8.GetBytes(text);
        }

        // ---- 公钥构造 ------------------------------------------------------------
        private static RSA CreatePublicKey()
        {
            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = HexToBytes(ModulusHex),
                Exponent = HexToBytes(ExponentHex),
            });
            return rsa;
        }

        private static byte[] HexToBytes(string hex)
        {
            if (string.IsNullOrEmpty(hex) || (hex.Length & 1) != 0)
                throw new FormatException("公钥十六进制长度非法");
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture);
            return bytes;
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
