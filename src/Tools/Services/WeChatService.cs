using Core.Interfaces;
using Core.Models;
using Core.Services;
using System.Collections;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace Tools.Services;

public class WeChatService: IWeChatService
{
    private static readonly HttpClient _httpClient = new HttpClient();

    private List<UserDetail> _userCache = null;

    private DateTime _lastCacheTime = DateTime.MinValue;

    private static readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1); // 异步锁，防止并发时多次请求 Token

    private readonly string BaseUrl = "https://qyapi.weixin.qq.com/cgi-bin";

    private readonly IStorageService _storageService;

    public WeChatService(IStorageService storageService)
    {
        _storageService = storageService;
    }

    private WeChatConfig Config => _storageService.ConfigModel.WeComConfig;

    // 获取 AccessToken (带本地缓存优化)
    public async Task<string> GetAccessToken()
    {
        // 1. 验证内存/持久化缓存是否有效
        // 逻辑改为：如果当前时间 + 5分钟 仍然小于 过期时间，说明 Token 还没过期
        if (!string.IsNullOrEmpty(Config.WeComAccessToken) &&
            DateTime.Now.AddMinutes(5) < Config.WeComTokenExpireTime)
        {
            return Config.WeComAccessToken;
        }

        // 2. 加锁请求新 Token
        await _tokenLock.WaitAsync();
        try
        {
            // 3. 内部双重检查（刚才报错可能就在这里，请务必检查这一行！！）
            if (!string.IsNullOrEmpty(Config.WeComAccessToken) &&
                DateTime.Now.AddMinutes(5) < Config.WeComTokenExpireTime)
            {
                return Config.WeComAccessToken;
            }


            // 动态获取当前的 CorpId 和 Secret
            string url = $"https://qyapi.weixin.qq.com/cgi-bin/gettoken?corpid={Config.WeComCorpId}&corpsecret={Config.WeComSecret}";

            var response = await _httpClient.GetFromJsonAsync<TokenResponse>(url);

            if (response?.ErrCode == 0)
            {
                // 3. 更新配置对象 (由于继承了 BindableBase，UI 会同步)
                Config.WeComAccessToken = response.access_token;
                Config.WeComTokenExpireTime = DateTime.Now.AddSeconds(response.expires_in);

                // 4. 持久化到 config.json
                _storageService.SaveAppConfig("WeComToken");

                return Config.WeComAccessToken;
            }
            else
            {
                LogService.Instance.AddLog("WeChatService", $"获取企业微信 Token 失败: {response?.ErrMsg}", "warning");
                return response?.ErrMsg;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<string> GetUserIdByRealName(string realName)
    {
        string token = await GetAccessToken();
        // 获取 1 号部门（根部门）及其子部门的所有成员
        string url = $"https://qyapi.weixin.qq.com/cgi-bin/user/list?access_token={token}&department_id=1&fetch_child=1";

        var response = await _httpClient.GetFromJsonAsync<UserListResponse>(url);

        if (response?.errcode == 0)
        {
            // 在列表中匹配姓名
            var user = response.userlist.FirstOrDefault(u => u.name == realName);
            return user?.userid;
        }
        return null;
    }

    public async Task<DeptSimpleListResponse> GetDepartmentsimplelist(int? parentId = null)
    {
        string token = await GetAccessToken();
        string url = $"{BaseUrl}/department/simplelist?access_token={token}";
        if (parentId.HasValue) url += $"&id={parentId}";

        return await _httpClient.GetFromJsonAsync<DeptSimpleListResponse>(url);
    }

    public async Task<DeptListResponse> GetDepartmentList(int? parentId = null)
    {
        string token = await GetAccessToken();
        // 使用 list 接口，而不是 simplelist
        string url = $"{BaseUrl}/department/list?access_token={token}";

        if (parentId.HasValue)
            url += $"&id={parentId}";

        var response = await _httpClient.GetFromJsonAsync<DeptListResponse>(url);
        return response;
    }

    public async Task<List<MeetingRoom>> GetMeetingRooms()
    {
        try
        {
            string token = await GetAccessToken();
            string url = $"{BaseUrl}/oa/meetingroom/list?access_token={token}";

            // 构造过滤参数（如果不传，默认返回有权限的所有会议室）
            var payload = new
            {
                // 可以根据需要增加 city, building 等过滤条件
            };

            var response = await _httpClient.PostAsJsonAsync(url, payload);
            var result = await response.Content.ReadFromJsonAsync<MeetingRoomListResponse>();

            if (result?.ErrCode == 0)
            {
                return result.meetingroom_list ?? new List<MeetingRoom>();
            }
            else
            {
                LogService.Instance.AddLog("WeChatService", $"获取会议室失败: {result?.ErrMsg}", "error");
                return new List<MeetingRoom>();
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("WeChatService", $"获取会议室异常: {ex.Message}", "error");

            return new List<MeetingRoom>();
        }
    }

    public async Task<UserListIdResponse> GetUserAndDeptList(string cursor = null)
    {
        string token = await GetAccessToken();
        string url = $"{BaseUrl}/user/list_id?access_token={token}";

        var payload = new UserListIdRequest { cursor = cursor };
        var response = await _httpClient.PostAsJsonAsync(url, payload);
        return await response.Content.ReadFromJsonAsync<UserListIdResponse>();
    }

    public async Task<List<UserDetail>> GetAllUsersAsync()
    {
        // 缓存 10 分钟，避免频繁请求
        if (_userCache != null && (DateTime.Now - _lastCacheTime).TotalMinutes < 10)
        {
            return _userCache;
        }

        string token = await GetAccessToken();
        // 获取根部门(1)及其下所有子部门(fetch_child=1)的详细成员信息
        string url = $"{BaseUrl}/user/list?access_token={token}&department_id=1&fetch_child=1";

        var response = await _httpClient.GetFromJsonAsync<UserListDetailResponse>(url);
        if (response?.ErrCode == 0)
        {
            _userCache = response.userlist;
            _lastCacheTime = DateTime.Now;
            return _userCache;
        }
        return new List<UserDetail>();
    }

    /// 创建日程
    public async Task<string> CreateSchedule(WeChatScheduleRequest request)
    {
        try
        {
            string token = await GetAccessToken();// 这里会自动处理缓存或刷新
            string url = $"{BaseUrl}/oa/schedule/add?access_token={token}";

            var response = await _httpClient.PostAsJsonAsync(url, request);
            var result = await response.Content.ReadFromJsonAsync<CreateScheduleResponse>();

            if (result?.ErrCode == 0)
            {
                return result.schedule_id;
            }
            else
            {
                LogService.Instance.AddLog("WeChatService", $"创建日程失败: {result?.ErrMsg}", "warning");
                return result?.ErrMsg;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("WeChatService", $"创建日程异常: {ex.Message}", "error");
            return null;
        }
    }

    // 获取日程
    public async Task<ScheduleDetail> GetScheduleDetailAsync(string scheduleId)
    {
        string token = await GetAccessToken();
        string url = $"{BaseUrl}/oa/schedule/get?access_token={token}";
        var payload = new { schedule_id_list = new[] { scheduleId } };

        var response = await _httpClient.PostAsJsonAsync(url, payload);
        var result = await response.Content.ReadFromJsonAsync<GetScheduleResponse>();
        return result?.schedule_list?.FirstOrDefault();
    }

    // 更新日程
    public async Task<bool> UpdateScheduleAsync(ScheduleDetail detail)
    {
        string token = await GetAccessToken();
        string url = $"{BaseUrl}/oa/schedule/update?access_token={token}";

        // 更新接口要求包体外层为 "schedule": { ... }
        var payload = new { schedule = detail };
        var response = await _httpClient.PostAsJsonAsync(url, payload);
        var result = await response.Content.ReadFromJsonAsync<WeChatBaseResponse>();
        return result?.ErrCode == 0;
    }

    public async Task<bool> DeleteSchedule(string scheduleId)
    {
        string token = await GetAccessToken();
        string url = $"{BaseUrl}/oa/schedule/del?access_token={token}";

        var payload = new { schedule_id = scheduleId };
        var response = await _httpClient.PostAsJsonAsync(url, payload);
        var result = await response.Content.ReadFromJsonAsync<WeChatBaseResponse>();

        return result?.ErrCode == 0;
    }


    // 将企业微信的 Unix 时间戳 (秒) 转换为本地 DateTime
    public static DateTime FromUnixTimestamp(uint timestamp)
    {
        if (timestamp == 0) return DateTime.Now;

        // 1. 使用 DateTimeOffset 将秒转换为 UTC 时间
        DateTimeOffset dateTimeOffset = DateTimeOffset.FromUnixTimeSeconds(timestamp);

        // 2. 转换为本地系统时区的时间 (例如北京时间)
        return dateTimeOffset.LocalDateTime;
    }


    // DateTime 转 Unix 时间戳 (uint)
    public static uint ToUnixTimestamp(DateTime dateTime)
    {
        return (uint)((DateTimeOffset)dateTime.ToUniversalTime()).ToUnixTimeSeconds();
    }

}

public class WeChatCallbackServer
{
    private readonly IStorageService _storageService;

    private HttpListener _listener;

    public WeChatCallbackServer(IStorageService storageService)
    {
        _storageService = storageService;
    }


    private WeChatConfig Config => _storageService.ConfigModel.WeComConfig;
    // 启动监听服务
    public void Start()
    {
        try
        {
            if (_listener != null && _listener.IsListening) return;

            _listener = new HttpListener();

            string prefix = $"http://{Config.CallbackUrl}:{Config.CallbackPort}{Config.CallbackPath}";

            _listener.Prefixes.Add(prefix);

            _listener.Start();

            LogService.Instance.AddLog("WeChatService", $"WeChatCallbackServer 服务已启动: {prefix}");

            _ = HandleRequests();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("WeChatService", $"WeChatCallbackServer 服务启动失败: {ex.Message}");

        }
    }

    private async Task HandleRequests()
    {
        while (_listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                var request = context.Request;
                var response = context.Response;

                if (request.HttpMethod == "GET")
                {
                    string signature = request.QueryString["msg_signature"];
                    string timestamp = request.QueryString["timestamp"];
                    string nonce = request.QueryString["nonce"];
                    string echostr = request.QueryString["echostr"];

                    // 使用持久化配置中的 Token, AESKey 和 CorpId
                    WXBizMsgCrypt wxcpt = new WXBizMsgCrypt(
                        Config.CallbackToken,
                        Config.CallbackEncodingAesKey,
                        Config.WeComCorpId);

                    string sEchoStr = "";
                    int ret = wxcpt.VerifyURL(signature, timestamp, nonce, echostr, ref sEchoStr);

                    if (ret == 0)
                    {
                        byte[] buffer = Encoding.UTF8.GetBytes(sEchoStr);
                        response.ContentLength64 = buffer.Length;
                        response.OutputStream.Write(buffer, 0, buffer.Length);
                    }
                    else
                    {
                        response.StatusCode = (int)HttpStatusCode.Forbidden;
                    }
                }
                response.Close();
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("WeChatService", $"WeChatCallbackServer 服务处理请求出错: {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        _listener?.Stop();
        _listener?.Close();
    }
}

//-40001 ： 签名验证错误
//-40002 :  xml解析失败
//-40003 :  sha加密生成签名失败
//-40004 :  AESKey 非法
//-40005 :  corpid 校验错误
//-40006 :  AES 加密失败
//-40007 ： AES 解密失败
//-40008 ： 解密后得到的buffer非法
//-40009 :  base64加密异常
//-40010 :  base64解密异常
class WXBizMsgCrypt
{
    string m_sToken;
    string m_sEncodingAESKey;
    string m_sReceiveId;
    enum WXBizMsgCryptErrorCode
    {
        WXBizMsgCrypt_OK = 0,
        WXBizMsgCrypt_ValidateSignature_Error = -40001,
        WXBizMsgCrypt_ParseXml_Error = -40002,
        WXBizMsgCrypt_ComputeSignature_Error = -40003,
        WXBizMsgCrypt_IllegalAesKey = -40004,
        WXBizMsgCrypt_ValidateCorpid_Error = -40005,
        WXBizMsgCrypt_EncryptAES_Error = -40006,
        WXBizMsgCrypt_DecryptAES_Error = -40007,
        WXBizMsgCrypt_IllegalBuffer = -40008,
        WXBizMsgCrypt_EncodeBase64_Error = -40009,
        WXBizMsgCrypt_DecodeBase64_Error = -40010
    };

    //构造函数
    // @param sToken: 企业微信后台，开发者设置的Token
    // @param sEncodingAESKey: 企业微信后台，开发者设置的EncodingAESKey
    // @param sReceiveId: 不同场景含义不同，详见文档说明
    public WXBizMsgCrypt(string sToken, string sEncodingAESKey, string sReceiveId)
    {
        m_sToken = sToken;
        m_sReceiveId = sReceiveId;
        m_sEncodingAESKey = sEncodingAESKey;
    }

    //验证URL
    // @param sMsgSignature: 签名串，对应URL参数的msg_signature
    // @param sTimeStamp: 时间戳，对应URL参数的timestamp
    // @param sNonce: 随机串，对应URL参数的nonce
    // @param sEchoStr: 随机串，对应URL参数的echostr
    // @param sReplyEchoStr: 解密之后的echostr，当return返回0时有效
    // @return：成功0，失败返回对应的错误码
    public int VerifyURL(string sMsgSignature, string sTimeStamp, string sNonce, string sEchoStr, ref string sReplyEchoStr)
    {
        int ret = 0;
        if (m_sEncodingAESKey.Length != 43)
        {
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_IllegalAesKey;
        }
        ret = VerifySignature(m_sToken, sTimeStamp, sNonce, sEchoStr, sMsgSignature);
        if (0 != ret)
        {
            return ret;
        }
        sReplyEchoStr = "";
        string cpid = "";
        try
        {
            sReplyEchoStr = Cryptography.AES_decrypt(sEchoStr, m_sEncodingAESKey, ref cpid); //m_sReceiveId);
        }
        catch (Exception)
        {
            sReplyEchoStr = "";
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_DecryptAES_Error;
        }
        if (cpid != m_sReceiveId)
        {
            sReplyEchoStr = "";
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_ValidateCorpid_Error;
        }
        return 0;
    }

    // 检验消息的真实性，并且获取解密后的明文
    // @param sMsgSignature: 签名串，对应URL参数的msg_signature
    // @param sTimeStamp: 时间戳，对应URL参数的timestamp
    // @param sNonce: 随机串，对应URL参数的nonce
    // @param sPostData: 密文，对应POST请求的数据
    // @param sMsg: 解密后的原文，当return返回0时有效
    // @return: 成功0，失败返回对应的错误码
    public int DecryptMsg(string sMsgSignature, string sTimeStamp, string sNonce, string sPostData, ref string sMsg)
    {
        if (m_sEncodingAESKey.Length != 43)
        {
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_IllegalAesKey;
        }
        XmlDocument doc = new XmlDocument();
        XmlNode root;
        string sEncryptMsg;
        try
        {
            doc.LoadXml(sPostData);
            root = doc.FirstChild;
            sEncryptMsg = root["Encrypt"].InnerText;
        }
        catch (Exception)
        {
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_ParseXml_Error;
        }
        //verify signature
        int ret = 0;
        ret = VerifySignature(m_sToken, sTimeStamp, sNonce, sEncryptMsg, sMsgSignature);
        if (ret != 0)
            return ret;
        //decrypt
        string cpid = "";
        try
        {
            sMsg = Cryptography.AES_decrypt(sEncryptMsg, m_sEncodingAESKey, ref cpid);
        }
        catch (FormatException)
        {
            sMsg = "";
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_DecodeBase64_Error;
        }
        catch (Exception)
        {
            sMsg = "";
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_DecryptAES_Error;
        }
        if (cpid != m_sReceiveId)
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_ValidateCorpid_Error;
        return 0;
    }

    //将企业号回复用户的消息加密打包
    // @param sReplyMsg: 企业号待回复用户的消息，xml格式的字符串
    // @param sTimeStamp: 时间戳，可以自己生成，也可以用URL参数的timestamp
    // @param sNonce: 随机串，可以自己生成，也可以用URL参数的nonce
    // @param sEncryptMsg: 加密后的可以直接回复用户的密文，包括msg_signature, timestamp, nonce, encrypt的xml格式的字符串,
    //						当return返回0时有效
    // return：成功0，失败返回对应的错误码
    public int EncryptMsg(string sReplyMsg, string sTimeStamp, string sNonce, ref string sEncryptMsg)
    {
        if (m_sEncodingAESKey.Length != 43)
        {
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_IllegalAesKey;
        }
        string raw = "";
        try
        {
            raw = Cryptography.AES_encrypt(sReplyMsg, m_sEncodingAESKey, m_sReceiveId);
        }
        catch (Exception)
        {
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_EncryptAES_Error;
        }
        string MsgSigature = "";
        int ret = 0;
        ret = GenarateSinature(m_sToken, sTimeStamp, sNonce, raw, ref MsgSigature);
        if (0 != ret)
            return ret;
        sEncryptMsg = "";

        string EncryptLabelHead = "<Encrypt><![CDATA[";
        string EncryptLabelTail = "]]></Encrypt>";
        string MsgSigLabelHead = "<MsgSignature><![CDATA[";
        string MsgSigLabelTail = "]]></MsgSignature>";
        string TimeStampLabelHead = "<TimeStamp><![CDATA[";
        string TimeStampLabelTail = "]]></TimeStamp>";
        string NonceLabelHead = "<Nonce><![CDATA[";
        string NonceLabelTail = "]]></Nonce>";
        sEncryptMsg = sEncryptMsg + "<xml>" + EncryptLabelHead + raw + EncryptLabelTail;
        sEncryptMsg = sEncryptMsg + MsgSigLabelHead + MsgSigature + MsgSigLabelTail;
        sEncryptMsg = sEncryptMsg + TimeStampLabelHead + sTimeStamp + TimeStampLabelTail;
        sEncryptMsg = sEncryptMsg + NonceLabelHead + sNonce + NonceLabelTail;
        sEncryptMsg += "</xml>";
        return 0;
    }

    public class DictionarySort : System.Collections.IComparer
    {
        public int Compare(object oLeft, object oRight)
        {
            string sLeft = oLeft as string;
            string sRight = oRight as string;
            int iLeftLength = sLeft.Length;
            int iRightLength = sRight.Length;
            int index = 0;
            while (index < iLeftLength && index < iRightLength)
            {
                if (sLeft[index] < sRight[index])
                    return -1;
                else if (sLeft[index] > sRight[index])
                    return 1;
                else
                    index++;
            }
            return iLeftLength - iRightLength;

        }
    }
    //Verify Signature
    private static int VerifySignature(string sToken, string sTimeStamp, string sNonce, string sMsgEncrypt, string sSigture)
    {
        string hash = "";
        int ret = 0;
        ret = GenarateSinature(sToken, sTimeStamp, sNonce, sMsgEncrypt, ref hash);
        if (ret != 0)
            return ret;
        if (hash == sSigture)
            return 0;
        else
        {
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_ValidateSignature_Error;
        }
    }

    public static int GenarateSinature(string sToken, string sTimeStamp, string sNonce, string sMsgEncrypt, ref string sMsgSignature)
    {
        ArrayList AL = new ArrayList();
        AL.Add(sToken);
        AL.Add(sTimeStamp);
        AL.Add(sNonce);
        AL.Add(sMsgEncrypt);
        AL.Sort(new DictionarySort());
        string raw = "";
        for (int i = 0; i < AL.Count; ++i)
        {
            raw += AL[i];
        }

        SHA1 sha;
        ASCIIEncoding enc;
        string hash = "";
        try
        {
            sha = new SHA1CryptoServiceProvider();
            enc = new ASCIIEncoding();
            byte[] dataToHash = enc.GetBytes(raw);
            byte[] dataHashed = sha.ComputeHash(dataToHash);
            hash = BitConverter.ToString(dataHashed).Replace("-", "");
            hash = hash.ToLower();
        }
        catch (Exception)
        {
            return (int)WXBizMsgCryptErrorCode.WXBizMsgCrypt_ComputeSignature_Error;
        }
        sMsgSignature = hash;
        return 0;
    }
}

class Cryptography
{
    public static UInt32 HostToNetworkOrder(UInt32 inval)
    {
        UInt32 outval = 0;
        for (int i = 0; i < 4; i++)
            outval = (outval << 8) + ((inval >> (i * 8)) & 255);
        return outval;
    }

    public static Int32 HostToNetworkOrder(Int32 inval)
    {
        Int32 outval = 0;
        for (int i = 0; i < 4; i++)
            outval = (outval << 8) + ((inval >> (i * 8)) & 255);
        return outval;
    }
    /// <summary>
    /// 解密方法
    /// </summary>
    /// <param name="Input">密文</param>
    /// <param name="EncodingAESKey"></param>
    /// <returns></returns>
    /// 
    public static string AES_decrypt(String Input, string EncodingAESKey, ref string corpid)
    {
        byte[] Key;
        Key = Convert.FromBase64String(EncodingAESKey + "=");
        byte[] Iv = new byte[16];
        Array.Copy(Key, Iv, 16);
        byte[] btmpMsg = AES_decrypt(Input, Iv, Key);

        int len = BitConverter.ToInt32(btmpMsg, 16);
        len = IPAddress.NetworkToHostOrder(len);


        byte[] bMsg = new byte[len];
        byte[] bCorpid = new byte[btmpMsg.Length - 20 - len];
        Array.Copy(btmpMsg, 20, bMsg, 0, len);
        Array.Copy(btmpMsg, 20 + len, bCorpid, 0, btmpMsg.Length - 20 - len);
        string oriMsg = Encoding.UTF8.GetString(bMsg);
        corpid = Encoding.UTF8.GetString(bCorpid);


        return oriMsg;
    }

    public static String AES_encrypt(String Input, string EncodingAESKey, string corpid)
    {
        byte[] Key;
        Key = Convert.FromBase64String(EncodingAESKey + "=");
        byte[] Iv = new byte[16];
        Array.Copy(Key, Iv, 16);
        string Randcode = CreateRandCode(16);
        byte[] bRand = Encoding.UTF8.GetBytes(Randcode);
        byte[] bCorpid = Encoding.UTF8.GetBytes(corpid);
        byte[] btmpMsg = Encoding.UTF8.GetBytes(Input);
        byte[] bMsgLen = BitConverter.GetBytes(HostToNetworkOrder(btmpMsg.Length));
        byte[] bMsg = new byte[bRand.Length + bMsgLen.Length + bCorpid.Length + btmpMsg.Length];

        Array.Copy(bRand, bMsg, bRand.Length);
        Array.Copy(bMsgLen, 0, bMsg, bRand.Length, bMsgLen.Length);
        Array.Copy(btmpMsg, 0, bMsg, bRand.Length + bMsgLen.Length, btmpMsg.Length);
        Array.Copy(bCorpid, 0, bMsg, bRand.Length + bMsgLen.Length + btmpMsg.Length, bCorpid.Length);

        return AES_encrypt(bMsg, Iv, Key);

    }
    private static string CreateRandCode(int codeLen)
    {
        string codeSerial = "2,3,4,5,6,7,a,c,d,e,f,h,i,j,k,m,n,p,r,s,t,A,C,D,E,F,G,H,J,K,M,N,P,Q,R,S,U,V,W,X,Y,Z";
        if (codeLen == 0)
        {
            codeLen = 16;
        }
        string[] arr = codeSerial.Split(',');
        string code = "";
        int randValue = -1;
        Random rand = new Random(unchecked((int)DateTime.Now.Ticks));
        for (int i = 0; i < codeLen; i++)
        {
            randValue = rand.Next(0, arr.Length - 1);
            code += arr[randValue];
        }
        return code;
    }

    private static String AES_encrypt(String Input, byte[] Iv, byte[] Key)
    {
        var aes = new RijndaelManaged();
        //秘钥的大小，以位为单位
        aes.KeySize = 256;
        //支持的块大小
        aes.BlockSize = 128;
        //填充模式
        aes.Padding = PaddingMode.PKCS7;
        aes.Mode = CipherMode.CBC;
        aes.Key = Key;
        aes.IV = Iv;
        var encrypt = aes.CreateEncryptor(aes.Key, aes.IV);
        byte[] xBuff = null;

        using (var ms = new MemoryStream())
        {
            using (var cs = new CryptoStream(ms, encrypt, CryptoStreamMode.Write))
            {
                byte[] xXml = Encoding.UTF8.GetBytes(Input);
                cs.Write(xXml, 0, xXml.Length);
            }
            xBuff = ms.ToArray();
        }
        String Output = Convert.ToBase64String(xBuff);
        return Output;
    }

    private static String AES_encrypt(byte[] Input, byte[] Iv, byte[] Key)
    {
        var aes = new RijndaelManaged();
        //秘钥的大小，以位为单位
        aes.KeySize = 256;
        //支持的块大小
        aes.BlockSize = 128;
        //填充模式
        //aes.Padding = PaddingMode.PKCS7;
        aes.Padding = PaddingMode.None;
        aes.Mode = CipherMode.CBC;
        aes.Key = Key;
        aes.IV = Iv;
        var encrypt = aes.CreateEncryptor(aes.Key, aes.IV);
        byte[] xBuff = null;

        #region 自己进行PKCS7补位，用系统自己带的不行
        byte[] msg = new byte[Input.Length + 32 - Input.Length % 32];
        Array.Copy(Input, msg, Input.Length);
        byte[] pad = KCS7Encoder(Input.Length);
        Array.Copy(pad, 0, msg, Input.Length, pad.Length);
        #endregion

        #region 注释的也是一种方法，效果一样
        //ICryptoTransform transform = aes.CreateEncryptor();
        //byte[] xBuff = transform.TransformFinalBlock(msg, 0, msg.Length);
        #endregion

        using (var ms = new MemoryStream())
        {
            using (var cs = new CryptoStream(ms, encrypt, CryptoStreamMode.Write))
            {
                cs.Write(msg, 0, msg.Length);
            }
            xBuff = ms.ToArray();
        }

        String Output = Convert.ToBase64String(xBuff);
        return Output;
    }

    private static byte[] KCS7Encoder(int text_length)
    {
        int block_size = 32;
        // 计算需要填充的位数
        int amount_to_pad = block_size - (text_length % block_size);
        if (amount_to_pad == 0)
        {
            amount_to_pad = block_size;
        }
        // 获得补位所用的字符
        char pad_chr = chr(amount_to_pad);
        string tmp = "";
        for (int index = 0; index < amount_to_pad; index++)
        {
            tmp += pad_chr;
        }
        return Encoding.UTF8.GetBytes(tmp);
    }
    /**
     * 将数字转化成ASCII码对应的字符，用于对明文进行补码
     * 
     * @param a 需要转化的数字
     * @return 转化得到的字符
     */
    static char chr(int a)
    {

        byte target = (byte)(a & 0xFF);
        return (char)target;
    }
    private static byte[] AES_decrypt(String Input, byte[] Iv, byte[] Key)
    {
        RijndaelManaged aes = new RijndaelManaged();
        aes.KeySize = 256;
        aes.BlockSize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = Key;
        aes.IV = Iv;
        var decrypt = aes.CreateDecryptor(aes.Key, aes.IV);
        byte[] xBuff = null;
        using (var ms = new MemoryStream())
        {
            using (var cs = new CryptoStream(ms, decrypt, CryptoStreamMode.Write))
            {
                byte[] xXml = Convert.FromBase64String(Input);
                byte[] msg = new byte[xXml.Length + 32 - xXml.Length % 32];
                Array.Copy(xXml, msg, xXml.Length);
                cs.Write(xXml, 0, xXml.Length);
            }
            xBuff = decode2(ms.ToArray());
        }
        return xBuff;
    }
    private static byte[] decode2(byte[] decrypted)
    {
        int pad = (int)decrypted[decrypted.Length - 1];
        if (pad < 1 || pad > 32)
        {
            pad = 0;
        }
        byte[] res = new byte[decrypted.Length - pad];
        Array.Copy(decrypted, 0, res, 0, decrypted.Length - pad);
        return res;
    }
}
