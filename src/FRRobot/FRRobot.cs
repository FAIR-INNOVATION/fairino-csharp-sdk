using CookComputing.XmlRpc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
//using System.Threading.Tasks;
using System.IO;
using System.Net.Sockets;
using System.Net;
using System.Net.Security;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using static System.Runtime.CompilerServices.RuntimeHelpers;
//using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Runtime.InteropServices.ComTypes;
using System.Xml.Linq;
using System.Data;
using System.Text.RegularExpressions;
using System.Globalization;
using static System.Net.WebRequestMethods;
using System.Runtime.Remoting.Channels;
using System.Security.AccessControl;
using System.IO.Ports;
using Fairino;
using System.Collections;
using System.Threading.Tasks;

namespace fairino
{
    public class Robot
    {
        ICallSupervisor proxy = null;

        const string SDK_VERSION = " C#SDK-V1.3.4  Web-4.0.3";

        private string robot_ip = "192.168.57.2";//机器人ip
        private int g_sock_com_err = (int)RobotError.ERR_SUCCESS;
        const int ROBOT_REALTIME_PORT = 20004;
        const int ROBOT_CMD_PORT = 8080;
        const int BUFFER_SIZE = 1024 * 4;
        const int MAX_CHECK_CNT_COM = 25;
        const int MAX_UPLOAD_FILE_SIZE = 500 * 1024 * 1024;//最大上传文件为2Mb
        private const int DOWNLOAD_POINT_TABLE_PORT = 20011;//点位表下载
        //private Socket sock_cli_cmd;//实时指令发送接收通讯
        //private Socket sock_cli_state;//实时状态反馈通讯
        private byte robot_realstate_exit = 0;//实时状态反馈线程循环标志
        private byte robot_instcmd_send_exit = 0;//实时发送数据循环标志
        private byte robot_instcmd_recv_exit = 0;//实时接受指令循环标志
        private byte robot_task_exit = 0;//检测通讯状态线程循环标志
        private bool is_sendcmd = false;
        private string g_sendbuf = "";
        private string g_recvbuf = "";

        private bool reconnEnable = true;  // 重连使能  
        private int reconnTimes = 1000;     // 重连次数  
        private int reconnPeriod = 200;    // 重连时间间隔（毫秒）

        private ROBOT_STATE_PKG robot_state_pkg;//状态反馈结构体

        private byte s_last_frame_cnt = 0;//上一个指令计数

        private int PauseMotionCnt = 0;

        private int ResumeMotionCnt = 0;

        private Log log = null;
        private int? _conveyorCounter = null;//传送带跟踪检测
        private double fileUploadPercent = 0;
        private StatusTCPClient sock_cli_state; //实时状态反馈通讯
        private TCPClient sock_cli_cmd;//实时指令发送接收通讯

        private int ReceivePortTimeout = 20000;//20004端口接受超时时间

        private FRUdpClient udpCmdClient;          // UDP客户端实例
        private MtlsLink mtlsLink;                 // mTLS 链路（certs/ 证书齐全时启用）
        private SslStream cmdSslStream;            // TCP 8080 加密通道（握手成功后有效）
        private readonly object reconnectLock = new object();  // 收发线程共用，防并发重连
        private DateTime lastReconnectAt = DateTime.MinValue;  // 上次重连完成时刻（防连环重连）
        private int reconnFailCnt = 0;                         // 握手失败计数（降噪打印）

        /// <summary>mTLS 是否启用（证书目录存在 client.crt/client.key/ca.crt 时自动启用）</summary>
        public bool IsEncryptEnabled
        {
            get { return mtlsLink != null && mtlsLink.Enabled; }
        }

        //mTLS 总开关：默认 false；在 RPC 初始化前置 false 强制明文模式
        public bool EnableMtls { get; set; } = false;

        //mTLS 证书目录：默认 null = SDK dll 同目录下的 certs/；须在 RPC() 之前设置
        public string MtlsCertDir { get; set; }
                                                   // 公开事件，外部可订阅
        /// <summary>TCP 8080 应答帧事件（解密后的原协议帧，mTLS/明文模式均触发）</summary>
        public event Action<string> OnTcpFrameReceived;

        public event UdpFrameReceivedHandler OnUdpFrameReceived
        {
            add
            {
                udpFrameHandlers += value;   /* 暂存：RPC 每次都会重建 udpCmdClient，不能只挂在实例上 */
                if (udpCmdClient != null) udpCmdClient.OnFrameReceived += value;
            }
            remove
            {
                udpFrameHandlers -= value;
                if (udpCmdClient != null) udpCmdClient.OnFrameReceived -= value;
            }
        }
        private UdpFrameReceivedHandler udpFrameHandlers;  // UDP 帧订阅者（跨 RPC 存活）

        private UInt16 frameCnt = 0;               // 帧计数器
        private bool udpConnected;           // UDP 连接状态标志

        private FRCNDEClient _cndeClient;

        public Robot()
        {
            proxy = XmlRpcProxyGen.Create<ICallSupervisor>();
            proxy.Timeout = 1800000;

            // 初始化 robot_state_pkg
            robot_state_pkg = new ROBOT_STATE_PKG();

            //_cndeClient = new FRCNDEClient(robot_state_pkg);
            // 传入回调，当 CNDE 客户端内部重连成功/失败时更新 g_sock_com_err
            _cndeClient = new FRCNDEClient(robot_state_pkg, (errCode) =>
            {
                g_sock_com_err = errCode;
            });
            
        }

        // 连接 CNDE 服务
        public int ConnectCNDE(string ip, int port = 20005)
        {
            
            int ret = _cndeClient.Connect(ip, port);
            //if (ret == 0)
            //    ret = _cndeClient.SetCNDEStart();
            return ret;
        }

        // 断开 CNDE 连接
        public void DisconnectCNDE()
        {
            _cndeClient.SetCNDEStop();
            _cndeClient.Close();
        }

        /**
         * @brief 配置机器人实时状态反馈的数据列表和更新周期（覆盖之前的配置）。
         * @param [in] states 要订阅的状态枚举列表，顺序决定数据包中的排列顺序。
         * @param [in] period 数据更新周期，单位毫秒，取值范围 [4, 1000]，默认 8ms。
         * @return 成功返回 0；失败返回错误码（如 ERR_STATE_INVALID、ERR_PARAM_VALUE 等）。
         */
        public int SetRobotRealtimeStateConfig(List<RobotState> states, int period)
        {
            if (IsSockComError())
                return g_sock_com_err;
            _cndeClient.SetCNDEStatePeriod(period);
            return _cndeClient.SetCNDEStateConfig(states, period);
        }

        /**
         * @brief 在现有状态反馈列表中添加一个状态项。
         * @param [in] state 要添加的状态枚举值。
         * @return 成功返回 0；失败返回错误码（如 ERR_STATE_ALREADY_EXISTS、ERR_STATE_INVALID 等）。
         */
        public int AddRobotRealtimeState(RobotState state)
        {
            if (IsSockComError())
                return g_sock_com_err;
            return _cndeClient.AddCNDEState(state);
        }

        /**
         * @brief 从现有状态反馈列表中删除一个状态项（至少保留一个状态）。
         * @param [in] state 要删除的状态枚举值。
         * @return 成功返回 0；失败返回负错误码（如 ERR_STATE_INVALID、ERR_NEED_AT_LEAST_ONE_STATE）。
         */
        public int DeleteRobotRealtimeState(RobotState state)
        {
            if (IsSockComError())
                return g_sock_com_err;
            return _cndeClient.DeleteCNDEState(state);
        }

        /**
         * @brief 仅修改状态反馈的更新周期，不改变状态列表。
         * @param [in] period 新的更新周期，单位毫秒，取值范围 [4, 1000]，默认 8ms。
         * @return 成功返回 0；失败返回错误码（如 ERR_PARAM_VALUE）。
         */
        public int SetRobotRealtimeStatePeriod(int period)
        {
            if (IsSockComError())
                return g_sock_com_err;
            return _cndeClient.SetCNDEStatePeriod(period);
        }

        /**
         * @brief 获取当前配置的状态反馈列表和更新周期。
         * @param [out] states 输出当前订阅的状态枚举列表。
         * @param [out] period 输出当前数据更新周期，单位毫秒。
         * @return 成功返回 0；失败返回负错误码。
         */
        public int GetRobotRealtimeStateConfig(out List<RobotState> states, out int period)
        {
            states = null;
            period = 0;
            if (IsSockComError())
                return g_sock_com_err;
            return _cndeClient.GetCNDEStateConfig(out states, out period);
        }

        /**
         * @brief 获取最新一帧的机器人实时状态数据（内部线程持续更新，此接口直接返回缓存数据）。
         * @param [out] pkg 引用参数，用于接收机器人状态数据（ROBOT_STATE_PKG 结构体）。
         * @return 成功返回 0；失败返回错误码（例如网络通信错误）。
         */
        public int GetRobotRealTimeState(ref ROBOT_STATE_PKG pkg)
        {
            if (IsSockComError())
            {
                //pkg = null;
                return g_sock_com_err;
            }
            if (_cndeClient != null)
            {
                pkg = _cndeClient.GetStateSnapshot();
            }
            else
            {
                pkg = robot_state_pkg;
            }
            return 0;
        }


        /// <summary>  
        /// 设置重连参数  
        /// </summary>  
        /// <param name="enable">是否使能，true:使能，false:不使能</param>  
        /// <param name="times">重连次数</param>  
        /// <param name="period">重连时间间隔（毫秒）</param>  
        public void SetReconnectParam(bool enable, int times, int period)
        {
            reconnEnable = enable;
            reconnTimes = times;
            reconnPeriod = period;
            //cnde重连参数配置
            if (_cndeClient != null)
            {
                _cndeClient.SetReconnectParam(enable, times, period);
            }
        }

        private void RobotStateRoutineThread()
        {
            byte[] recvbuf = new byte[BUFFER_SIZE];
            byte[] tmp_recvbuf = new byte[BUFFER_SIZE];
            byte[] state_pkg = new byte[BUFFER_SIZE];
            //int i;
            //byte find_head_flag = 0;
            //UInt16 index = 0;
            //UInt16 len = 0;
            //UInt16 tmp_len = 0;
            //int recvbyte = 0;

            //long start = 0;

            sock_cli_state = new StatusTCPClient(robot_ip, ROBOT_REALTIME_PORT);
            sock_cli_state.SetReconnectParam(reconnEnable, reconnTimes, reconnPeriod);//断线重连参数
            sock_cli_state.SetLog(log);
            bool brtn = sock_cli_state.Connect();
            if (!brtn)
            {
                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                if (log != null)
                {
                    log.LogError("sdk connect robot runtime fail");
                }
                return;
            }
            try
            {
                while (robot_realstate_exit == 0)
                {
                    try
                    {
                        // 在访问 Socket 前检查连接状态
                        if (!sock_cli_state.IsConnected())
                        {
                            Console.WriteLine("Socket is not connected, attempting reconnect...");
                            if (!sock_cli_state.ReConnect())
                            {
                                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                                break; // 重连失败则退出循环
                            }
                        }

                        // 确保 Socket 不为 null
                        if (sock_cli_state.mSocket == null)
                        {
                            Console.WriteLine("Socket is null, reconnecting...");
                            sock_cli_state.ReConnect();
                            continue;
                        }
                        //DateTime dateTimeS = DateTime.Now;
                        //start = (long)(dateTimeS.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

                        // 设置 Receive 超时时间为 100ms
                        sock_cli_state.mSocket.ReceiveTimeout = ReceivePortTimeout;

                        // 启用 TCP KeepAlive
                        sock_cli_state.mSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                        uint keepAliveTime = 1000;     // 100ms后开始探测
                        uint keepAliveInterval = 1000; // 100ms探测间隔
                  
                        byte[] keepAliveConfig = new byte[12];
                        BitConverter.GetBytes((uint)1).CopyTo(keepAliveConfig, 0);
                        BitConverter.GetBytes(keepAliveTime).CopyTo(keepAliveConfig, 4);
                        BitConverter.GetBytes(keepAliveInterval).CopyTo(keepAliveConfig, 8);
                        sock_cli_state.mSocket.IOControl(IOControlCode.KeepAliveValues, keepAliveConfig, null);
                        // Console.WriteLine("start recv a pkg...");
                        int recvRtn = sock_cli_state.RecvPkg(state_pkg, Marshal.SizeOf(robot_state_pkg));
                        if (recvRtn != 0)
                        {
                            g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                            return;
                        }
                        else
                        {
                            IntPtr structPtr = Marshal.AllocHGlobal(Marshal.SizeOf(robot_state_pkg));
                            Marshal.Copy(state_pkg, 0, structPtr, Marshal.SizeOf(robot_state_pkg));

                            robot_state_pkg = (ROBOT_STATE_PKG)Marshal.PtrToStructure(structPtr, typeof(ROBOT_STATE_PKG));
                            Marshal.FreeHGlobal(structPtr);
                            Array.Clear(state_pkg, 0, state_pkg.Length);

                            // Console.WriteLine("has a pkg...");
                        }
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        Console.WriteLine($"Receive timed out, 错误码={ex.ErrorCode}, 消息={ex.Message}");
                        if (!sock_cli_state.ReConnect())
                        {
                            Console.WriteLine($"断线重连失败");
                            g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                            break;
                        }
                        else
                        {
                            g_sock_com_err = (int)RobotError.ERR_SUCCESS;
                            Console.WriteLine("断线重连成功");
                        }
                    }
                    catch (ObjectDisposedException ex)
                    {
                        int lastError = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        Console.WriteLine($"Socket was disposed: {ex.Message}, 最后Win32错误={lastError}");
                        if (!sock_cli_state.ReConnect())
                        {
                            g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                            break;
                        }
                        else
                        {
                            g_sock_com_err = (int)RobotError.ERR_SUCCESS;
                            Console.WriteLine("断线重连成功");
                        }
                    }
                    catch (SocketException ex)  // 捕获其他Socket异常
                    {
                        Console.WriteLine($"Socket异常: 错误码={ex.ErrorCode}, Socket错误={ex.SocketErrorCode}, 消息={ex.Message}");
                        if (!sock_cli_state.ReConnect())
                        {
                            g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                            break;
                        }
                        else
                        {
                            g_sock_com_err = (int)RobotError.ERR_SUCCESS;
                            Console.WriteLine("断线重连成功");
                        }
                    }
                    catch (Exception ex)
                    {
                        int lastError = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        Console.WriteLine($"Unexpected error: {ex.Message}, 最后Win32错误: {lastError}");
                        if (!sock_cli_state.ReConnect())
                        {
                            g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                            break;
                        }
                        else
                        {
                            g_sock_com_err = (int)RobotError.ERR_SUCCESS;
                            Console.WriteLine("断线重连成功");
                        }
                    }

                }
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("get robot state pkg fail");
                }
            }
            if (sock_cli_state.mSocket != null)
            {
                sock_cli_state.Close();
                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
            }
        }

        //20004端口接收超时时间
        public void SetReceivePortTimeout(int receivetime)
        {
            ReceivePortTimeout = receivetime;
        }

        //重连状态  false:未重连   true:重连
        public bool GetReconnectState()
        {
            //return sock_cli_state.GetReconnState();
            return _cndeClient != null ? _cndeClient.GetReconnectState() : false;
        }

        /**
        * @brief 即时指令发送处理线程 
        */
        private void RobotInstCmdSendRoutineThread()
        {
            int sendbyte = 0;
            int sendWaitMs = 0;   /* 加密会话未就绪的累计等待时间（超时触发重连） */

            /* 建立通讯 */
            sock_cli_cmd = new TCPClient(robot_ip, ROBOT_CMD_PORT);
            sock_cli_cmd.SetReconnectParam(reconnEnable, reconnTimes, reconnPeriod);//断线重连参数
            sock_cli_cmd.SetLog(log);
            bool brtn = sock_cli_cmd.Connect();
            if (!brtn)
            {
                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                if (log != null)
                {
                    log.LogError("send cmd connect fail");
                }
                return;
            }

            /* ---------- TCP 8080 mTLS 握手（连接建立后立即执行） ---------- */
            cmdSslStream = null;
            if (mtlsLink != null && mtlsLink.Enabled)
            {
                try
                {
                    cmdSslStream = mtlsLink.WrapTcp(sock_cli_cmd.mSocket, robot_ip);
                    Console.WriteLine("[FRRobot 8080 mTLS] #############TCP 8080 mTLS handshake OK###############");
                }
                catch (Exception ex)
                {
                    /* 握手失败：保持加密模式不降级，直接报错提醒 */
                    Console.WriteLine($"[FRRobot] 错误：TCP mTLS handshake failed: {ex.Message}");
                    Console.WriteLine("[FRRobot] 错误：握手失败，保持加密模式不降级——" +
                                      "请检查①机器人端加密开关是否开启 ②证书是否被吊销/过期 ③两端证书是否同一套");
                    cmdSslStream = null;
                    /* mtlsLink / udpCmdClient.Mtls 保持不动：后续以加密模式重试 */
                }
            }

            try
            {
                while (robot_instcmd_send_exit == 0)
                {
                    try
                    {
                        if (is_sendcmd && g_sendbuf.Length > 0)
                        {
                            byte[] sendCmdBytes = System.Text.Encoding.UTF8.GetBytes(g_sendbuf);
                            if (cmdSslStream != null)
                            {
                                /* mTLS 模式：原帧直发，通道自动加密（无长度前缀） */
                                cmdSslStream.Write(sendCmdBytes, 0, sendCmdBytes.Length);
                                sendbyte = sendCmdBytes.Length;
                            }
                            else if (mtlsLink != null && mtlsLink.Enabled)
                            {
                                /* 加密模式下会话未就绪（cmdSslStream 为 null）：
                                 * 绝不走明文 Send——明文帧会被机器人判 wrong version
                                 * number 拒掉并污染正在握手的新连接。
                                 * 等待累计 300ms 未恢复则主动触发重连（与 CNDE 同节奏） */
                                sendWaitMs += 10;
                                if (sendWaitMs >= 300)
                                {
                                    sendWaitMs = 0;
                                    if (!ReconnectTls())
                                    {
                                        Console.WriteLine("[FRRobot] 错误：重连失败，加密连接不可用——" +
                                                          "请检查机器人端加密开关与证书");
                                        g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                                        return;
                                    }
                                }
                                Thread.Sleep(10);
                                continue;
                            }
                            else
                            {
                                sendbyte = sock_cli_cmd.mSocket.Send(sendCmdBytes);
                            }
                            if (sendbyte < 0)
                            {
                                sock_cli_cmd.Close();
                                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                                if (log != null)
                                {
                                    log.LogError("send cmd fail");
                                }
                                return;
                            }
                            is_sendcmd = false;
                        }
                        else
                        {
                            Thread.Sleep(10);
                        }
                    }
                    catch
                    {
                        if (ReconnectTls())
                        {
                            //continue;
                        }
                        else
                        {
                            if (log != null)
                            {
                                log.LogError("SDK Disconnected from robot, try to reconnect robot failed!");
                                log.LogError("send cmd fail");
                            }
                            return;
                        }
                    }

                }
            }
            catch
            {
                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                if (log != null)
                {
                    log.LogError("send cmd exception");
                }
                return;
            }


            if (sock_cli_cmd.mSocket != null)
            {
                sock_cli_cmd.Close();
                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
            }
        }
        /* 断线重连 + mTLS 重新握手（发送/接收线程共用）。
         * 注意：TCPClient.ReConnect 只重建 TCP socket，不重做握手——不补这一手，
         * 重连后 cmdSslStream 仍绑在旧 socket 上，C# 在新连接上永远不发
         * ClientHello，机器人端表现为 handshake REJECTED (no error detail)。 */
        private bool ReconnectTls()
        {
            lock (reconnectLock)
            {
                /* 8 秒内刚完成过重连：本次是另一线程的旧异常触发，
                 * 跳过防连环重连（否则收发两线程互相把对方刚建好的连接又关掉） */
                if (cmdSslStream != null && (DateTime.Now - lastReconnectAt).TotalSeconds < 8)
                    return true;

                Console.WriteLine("[FRRobot] TCP 8080 连接断开，正在重连...");
                if (cmdSslStream != null)
                {
                    try { cmdSslStream.Dispose(); } catch { }
                    cmdSslStream = null;
                }
                if (!sock_cli_cmd.ReConnect())
                {
                    return false;   /* ReConnect 内部循环重试，静默 */
                }
                if (mtlsLink != null && mtlsLink.Enabled)
                {
                    try
                    {
                        cmdSslStream = mtlsLink.WrapTcp(sock_cli_cmd.mSocket, robot_ip);
                        reconnFailCnt = 0;
                        Console.WriteLine("[FRRobot] TCP 8080 重连成功");
                    }
                    catch (Exception ex)
                    {
                        /* 重连期间的握手失败属正常重试过程：降噪打印，
                         * 只在第 1 次和第 10 次提示，避免刷屏误导 */
                        cmdSslStream = null;
                        reconnFailCnt++;
                        if (reconnFailCnt == 1 || reconnFailCnt % 10 == 0)
                            Console.WriteLine($"[FRRobot] TCP 8080 加密通道不可用，自动重试中" +
                                              $"（第 {reconnFailCnt} 次）：{ex.Message}");
                        /* mtlsLink 保持：继续以加密模式等待下次重连 */
                    }
                }
                g_sock_com_err = (int)RobotError.ERR_SUCCESS;
                lastReconnectAt = DateTime.Now;
                return true;
            }
        }

        private void RobotInstCmdRecvRoutineThread()
        {
            int recvbyte;

            try
            {
                while (robot_instcmd_recv_exit == 0)
                {
                    g_recvbuf = "";
                    try
                    {
                        //Console.WriteLine($"now recv 8080 cmd");
                        if (cmdSslStream != null)
                        {
                            /* mTLS 模式：SSL 通道读，读到即原协议帧 */
                            byte[] recvBytes = new byte[BUFFER_SIZE];
                            recvbyte = cmdSslStream.Read(recvBytes, 0, recvBytes.Length);
                            if (recvbyte < 0)
                            {
                                sock_cli_cmd.Close();
                                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                                if (log != null)
                                {
                                    log.LogError("recv cmd fail");
                                }
                                return;
                            }
                            g_recvbuf = System.Text.Encoding.UTF8.GetString(recvBytes, 0, recvbyte);
                            try { OnTcpFrameReceived?.Invoke(g_recvbuf); } catch { }
                        }
                        else if (mtlsLink != null && mtlsLink.Enabled)
                        {
                            /* 加密模式但会话未就绪（初始握手失败/重连中）：
                             * 不做明文 recv——等待发送线程或异常路径触发重连 */
                            Thread.Sleep(200);
                            continue;
                        }
                        else
                        {
                            byte[] recvBytes = new byte[BUFFER_SIZE];
                            recvbyte = sock_cli_cmd.mSocket.Receive(recvBytes);
                            if (recvbyte < 0)
                            {
                                sock_cli_cmd.Close();
                                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                                if (log != null)
                                {
                                    log.LogError("recv cmd fail");
                                }
                                return;
                            }
                            if (recvbyte == 0)
                            {
                                /* 明文模式下连接被机器人主动关闭：机器人端开启加密时
                                 * 会拒绝明文连接（握手失败即关），表现为 recv 返回 0 */
                                Console.WriteLine("[FRRobot] 连接被机器人关闭——机器人端可能已开启加密，" +
                                                  "SDK 当前为明文模式。请检查两端加密开关是否一致");
                                throw new IOException("peer closed connection (robot may have encryption enabled)");
                            }
                            g_recvbuf = System.Text.Encoding.UTF8.GetString(recvBytes, 0, recvbyte);
                            try { OnTcpFrameReceived?.Invoke(g_recvbuf); } catch { }
                        }

                    }
                    catch (Exception)
                    {
                        if (ReconnectTls())
                        {
                            continue;
                        }
                        else
                        {
                            if (log != null)
                            {
                                log.LogError("SDK Disconnected from robot, try to reconnect robot failed!");
                                log.LogError("send cmd fail");
                            }
                            return;
                        }
                    }
                }
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("recv cmd exception");
                }
            }
            if (sock_cli_cmd.mSocket != null)
            {
                sock_cli_cmd.Close();
                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
            }
            return;
        }

        private void RobotTaskRoutineThread()
        {
            byte s_isFirst = 0;
            byte s_check_cnt = 0;
            UInt32 s_last_time = 0;

            while (robot_task_exit == 0)
            {
                
                    //if (g_sock_com_err == (int)RobotError.ERR_SUCCESS && sock_cli_state.mSocket != null)//如果当前没出错
                if (g_sock_com_err == (int)RobotError.ERR_SUCCESS && _cndeClient.IsConnected())//如果当前没出错
                {
                    //打时间戳
                    UInt32 curtime = (UInt32)DateTime.UtcNow.TimeOfDay.TotalMilliseconds;

                    if (s_isFirst == 0)
                    {
                        s_last_frame_cnt = robot_state_pkg.frame_cnt;
                        s_last_time = curtime;
                        s_isFirst = 1;
                    }
                    else
                    {
                        if (((robot_state_pkg.frame_cnt - s_last_frame_cnt) == 0) && ((curtime - s_last_time) < 10 * 30))//两次帧计数相同，正常帧计数是累加的
                        {

                            s_check_cnt++;
                            if (s_check_cnt >= MAX_CHECK_CNT_COM)
                            {
                                if (!reconnEnable)
                                {
                                    g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                                }

                                //if (log != null)
                                //{
                                //    log.LogError("robot task loss pkg");
                                //}
                                s_check_cnt = 0;
                            }
                        }
                        else
                        {
                            s_check_cnt = 0;
                        }

                        s_last_frame_cnt = robot_state_pkg.frame_cnt;
                        s_last_time = curtime;
                    }
                }

                Thread.Sleep(30);
            }

            s_isFirst = 0;

            return;
        }

        /**
        * @brief  与机器人控制器建立通讯
        * @param  [in] ip  控制器IP地址，出场默认为192.168.58.2
        * @return 错误码
        */
        public int RPC(string ip)
        {
            Console.WriteLine("rpr start in rpc is null");
            robot_instcmd_send_exit = 0;
            robot_instcmd_recv_exit = 0;
            robot_realstate_exit = 0;
            robot_task_exit = 0;
            string url = $"http://{ip}:20003/RPC2";
            proxy.Url = url;
            robot_ip = ip;
            robot_ip = ip;
            g_sock_com_err = (int)RobotError.ERR_SUCCESS;

            /* ---- mTLS 证书校验（本地检查，放最前）：开了加密但证书缺失必须报错，
             * 不能静默按明文连下去——否则客户以为走的是加密链路 ---- */
            if (EnableMtls)
            {
                mtlsLink = new MtlsLink(MtlsCertDir);
                if (!mtlsLink.Enabled)
                {
                    string msg = $"mTLS 已开启但证书缺失：{mtlsLink.CertDir} 缺少 {mtlsLink.MissingCerts}，" +
                                  "请放入 client.crt/client.key/ca.crt，或将 EnableMtls 置 false 走明文";
                    Console.WriteLine($"[FRRobot] {msg}");
                    log?.LogError(msg);
                    g_sock_com_err = (int)RobotError.ERR_CMD_TLS_CERT_NOT_FOUND;
                    return g_sock_com_err;
                }
            }

            /* ---- CNDE 连接（端口 20005）提前：先建好实时状态通道 ---- */
            _cndeClient.SetReconnectParam(reconnEnable, reconnTimes, reconnPeriod);
            int cndeRet = ConnectCNDE(ip, 20005);
            if (cndeRet != 0)
            {
                log?.LogError($"CNDE 连接失败，错误码：{cndeRet}");
                g_sock_com_err = (int)RobotError.ERR_SOCKET_COM_FAILED;
                return (int)RobotError.ERR_SOCKET_COM_FAILED;   /* 保持原有语义：CNDE 连接失败返回 -2 */
            }
            else
            {
                log?.LogInfo($"CNDE 连接成功 {ip}:20005");
            }

            /* ---- 指令协议加密状态一致性校验（必须在 UDP/DTLS 握手之前）----
             * SDK 端 EnableMtls 与服务端 TLS 使能状态必须一致：
             * 不一致时继续连接只会得到难查的握手失败，直接返回错误码 */
            bool robotServerTLSEnable = false;
            int tlsRtn = GetTLSEnableState(ref robotServerTLSEnable);
            if (tlsRtn == (int)RobotError.ERR_RPC_ERROR)
            {
                /* 老固件无 GetTLSEnableState 接口：视为服务端未使能，继续按明文连接 */
                log?.LogWarn("GetTLSEnableState unsupported by controller, assume plaintext");
                robotServerTLSEnable = false;
            }
            else if (tlsRtn != 0)
            {
                /* 置错误码锁死 SDK：否则后续调用会打到半初始化状态
                 * （CNDE 已连、8080 线程与 UDP 未起），卡在 XML-RPC 超时上 */
                g_sock_com_err = tlsRtn;
                return tlsRtn;
            }
            if (robotServerTLSEnable != EnableMtls)
            {
                log?.LogError($"TLS enable state mismatch: sdk={EnableMtls}, server={robotServerTLSEnable}");
                DisconnectCNDE();   /* 已连上的 20005 通道一并断开，避免下次 RPC 复用旧状态 */
                g_sock_com_err = (int)RobotError.ERR_CMD_TLS_ENABLE_STATE;
                return g_sock_com_err;
            }

            // 初始化 UDP 客户端并连接（端口固定为20007）
            try
            {
                // 如果已有实例，先关闭
                udpCmdClient?.Close();
                udpCmdClient = new FRUdpClient();
                if (udpFrameHandlers != null)
                {
                    udpCmdClient.OnFrameReceived += udpFrameHandlers;   /* 补挂 RPC 之前/上一轮已订阅的回调 */
                }

                /* ---------- mTLS 挂载（必须在 Connect 之前：Connect 内做 DTLS 握手） ----------
                 * EnableMtls=true 时证书已在 RPC 开头校验齐全，这里只挂链路 */
                if (!EnableMtls)
                {
                    Console.WriteLine("[FRRobot] mTLS disabled by switch, plaintext mode");
                }
                else
                {
                    udpCmdClient.Mtls = mtlsLink;
                    Console.WriteLine("[FRRobot] mTLS enabled (certs found)");
                    log?.LogInfo("mTLS enabled");
                }
                if (log == null)
                {
                    Console.WriteLine("log in rpc is null");
                }
                int udpResult = udpCmdClient.Connect(ip, 20007);
                if (udpResult == 0)
                {
                    udpConnected = true;
                    log?.LogInfo($"UDP连接成功 {ip}:20007");
                }
                else
                {
                    udpConnected = false;
                    log?.LogError($"UDP连接失败 {ip}:20007，错误码：{udpResult}");
                    // UDP 连接失败不影响 XML-RPC 主流程
                }
            }
            catch (Exception ex)
            {
                udpConnected = false;
                log?.LogError($"UDP连接异常：{ex.Message}");
            }

            /* （mTLS 初始化已前移到 UDP Connect 之前——见下方） */

            //Thread stateThread = new Thread(RobotStateRoutineThread);
            //stateThread.Start();
            Thread cmdsendThread = new Thread(RobotInstCmdSendRoutineThread);
            cmdsendThread.Start();
            Thread.Sleep(2000);
            if (IsSockComError())
            {
                if (log != null)
                {
                    log.LogInfo($"RPC {ip}");
                }

                return g_sock_com_err;
            }
            Thread cmdrecvThread = new Thread(RobotInstCmdRecvRoutineThread);
            cmdrecvThread.Start();
            Thread taskThread = new Thread(RobotTaskRoutineThread);
            taskThread.Start();
            if (log != null)
            {
                log.LogInfo($"RPC {ip}");
            }


            return g_sock_com_err;
        }

        /**
         * @brief  与机器人控制器关闭通讯
         * @return 错误码
         */
        public int CloseRPC()
        {
            robot_instcmd_send_exit = 1;
            robot_instcmd_recv_exit = 1;
            robot_realstate_exit = 1;
            robot_task_exit = 1;

            DisconnectCNDE();
            Thread.Sleep(100);

            udpCmdClient?.Close();   /* RPC 在 CNDE/TLS 校验阶段提前返回时 udpCmdClient 尚未创建 */

            if (sock_cli_cmd.mSocket != null)
            {
                sock_cli_cmd.mSocket.Close();

            }

            //if (sock_cli_state.mSocket != null)
            //{
            //    sock_cli_state.mSocket.Close();
            //}


            g_sock_com_err = (int)RobotError.ERR_SUCCESS;

            if (log != null)
            {
                log.LogInfo("Close RPC");
                log.LogInfo("Close UDP");
                log.LogInfo("Close CNDE");
            }

            if (log != null)
            {
                log.LogClose();
            }

            return 0;
        }

        /**
        * @brief  获取机器人指令协议服务端TLS加密使能状态
        * @param [out] enable 0-未使能；1-使能
        * @return 错误码
        */
        public int GetTLSEnableState(ref bool enable)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetTLSEnableState();
                int errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    enable = Convert.ToInt32(result[1]) == 1;
                }
                else
                {
                    log?.LogError($"execute GetTLSEnableState fail {errcode}");
                }
                log?.LogInfo($"GetTLSEnableState(ref {enable}) : {errcode}");
                return errcode;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                log?.LogWarn($"RPC non-communication exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  查询SDK版本号
         * @param  [out] version   SDK版本号
         * @return  错误码
         */
        public int GetSDKVersion(ref string version)
        {
            version = SDK_VERSION;
            if (log != null)
            {
                log.LogInfo($"GetSDKVersion(ref {version})");
            }
            return 0;
        }

        /**
         * @brief  获取控制器IP
         * @param  [out] ip  控制器IP
         * @return  错误码
         */
        public int GetControllerIP(ref string ip)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                string ipAddress = "";
                object[] result = proxy.GetControllerIP(ipAddress);
                int rtn = (int)result[0];
                ip = (string)result[1];

                if (log != null)
                {
                    log.LogInfo($"GetSDKVersion(ref {ip}) : {rtn}");
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        public int GetSafetyCode()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (robot_state_pkg.safety_stop0_state == 1 || robot_state_pkg.safety_stop1_state == 1)
            {
                return 99;
            }

            return 0;
        }
        /**
         * @brief 控制机器人手自动模式切换
         * @param [in] mode 0-自动模式，1-手动模式
         * @return 错误码
         */
        public int Mode(int mode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.Mode(mode);
                if (log != null)
                {
                    log.LogInfo($"Mode({mode}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  控制机器人进入或退出拖动示教模式
         * @param  [in] state 0-退出拖动示教模式，1-进入拖动示教模式
         * @return  错误码
         */
        public int DragTeachSwitch(byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.DragTeachSwitch(state);
                if (log != null)
                {
                    log.LogInfo($"DragTeachSwitch({state}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  查询机器人是否处于拖动示教模式
         * @param  [out] state 0-非拖动示教模式，1-拖动示教模式
         * @return  错误码
         */
        public int IsInDragTeach(ref byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                if (robot_state_pkg.robot_state == 4)
                {
                    state = 1;
                }
                else
                {
                    state = 0;
                }
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"IsInDragTeach(ref {state}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  控制机器人上使能或下使能，机器人上电后默认自动上使能
         * @param  [in] state  0-下使能，1-上使能
         * @return  错误码
         */
        public int RobotEnable(byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.RobotEnable(state);
                if (log != null)
                {
                    log.LogInfo($"RobotEnable(ref {state}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError($"RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 开始奇异位姿保护
        * @param [in] protectMode 奇异保护模式，0：关节模式；1-笛卡尔模式
        * @param [in] minShoulderPos 肩奇异调整范围(mm), 默认100
        * @param [in] minElbowPos 肘奇异调整范围(mm), 默认50
        * @param [in] minWristPos 腕奇异调整范围(°), 默认10
        * @return 错误码
        */
        public int SingularAvoidStart(int protectMode, double minShoulderPos, double minElbowPos, double minWristPos)
        {

            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SingularAvoidStart(protectMode, minShoulderPos, minElbowPos, minWristPos);

                if (log != null)
                {
                    log.LogInfo($"SingularAvoidStart({protectMode}, {minShoulderPos}, {minElbowPos}, {minWristPos}) : {rtn}");
                }

                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError($"RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 停止奇异位姿保护
        * @return 错误码
*/
        public int SingularAvoidEnd()
        {

            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SingularAvoidEnd();

                if (log != null)
                {
                    log.LogInfo($"SingularAvoidEnd : {rtn}");
                }

                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError($"RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  jog点动
         * @param  [in]  refType 0-关节点动，2-基坐标系下点动，4-工具坐标系下点动，8-工件坐标系下点动
         * @param  [in]  nb 1-关节1(或x轴)，2-关节2(或y轴)，3-关节3(或z轴)，4-关节4(或绕x轴旋转)，5-关节5(或绕y轴旋转)，6-关节6(或绕z轴旋转)
         * @param  [in]  dir 0-负方向，1-正方向
         * @param  [in]  vel 速度百分比，[0~100]
         * @param  [in]  acc 加速度百分比， [0~100]
         * @param  [in]  max_dis 单次点动最大角度，单位[°]或距离，单位[mm]
         * @return  错误码
         */
        public int StartJOG(int refType, int nb, int dir, float vel, float acc, float max_dis)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.StartJOG(refType, nb, dir, vel, acc, max_dis);
                if (log != null)
                {
                    log.LogInfo($"StartJOG({refType}, {nb}, {dir}, {vel}, {acc}, {max_dis}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  jog点动减速停止
         * @param  [in]  stopType  1-关节点动停止，3-基坐标系下点动停止，5-工具坐标系下点动停止，9-工件坐标系下点动停止
         * @return  错误码
         */
        public int StopJOG(byte stopType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.StopJOG(stopType);
                if (log != null)
                {
                    log.LogInfo($"StopJOG({stopType}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief jog点动立即停止
         * @return  错误码
         */
        public int ImmStopJOG()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ImmStopJOG();
                if (log != null)
                {
                    log.LogInfo($"ImmStopJOG() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief  关节空间运动
        * @param  [in] jopublic int_pos  目标关节位置,单位deg
        * @param  [in] desc_pos   目标笛卡尔位姿
        * @param  [in] tool  工具坐标号，范围[0~14]
        * @param  [in] user  工件坐标号，范围[0~14]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] epos  扩展轴位置，单位mm
        * @param  [in] blendT [-1.0]-运动到位(阻塞)，[0~500.0]-平滑时间(非阻塞)，单位ms
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @return  错误码
        */
        public int MoveJ(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, ExaxisPos epos, float blendT, byte offset_flag, DescPose offset_pos)
        {
            int rtn;
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] joint = joint_pos.jPos;
                double[] desc = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                double[] exteraxis = epos.ePos;
                double[] offect = new double[6] { offset_pos.tran.x, offset_pos.tran.y, offset_pos.tran.z, offset_pos.rpy.rx, offset_pos.rpy.ry, offset_pos.rpy.rz };
                rtn = proxy.MoveJ(joint, desc, tool, user, vel, acc, ovl, exteraxis, blendT, offset_flag, offect);
                if (log != null)
                {
                    log.LogInfo($"MoveJ({joint[0]},{joint[1]},{joint[2]},{joint[3]},{joint[4]},{joint[5]},{desc[0]},{desc[1]},{desc[2]},{desc[3]},{desc[4]},{desc[5]},{tool},{user},{vel},{acc},{ovl}," +
                        $"{epos.ePos[0]},{epos.ePos[1]},{epos.ePos[2]},{epos.ePos[3]},{blendT},{offset_flag},{offect[0]},{offect[1]},{offect[2]},{offect[3]},{offect[4]},{offect[5]}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;

            }
        }


        /**
     * @brief  笛卡尔空间直线运动(重载函数1 增加blendMode)
     * @param  [in] joint_pos  目标关节位置,单位deg
     * @param  [in] desc_pos   目标笛卡尔位姿
     * @param  [in] tool  工具坐标号，范围[1~15]
     * @param  [in] user  工件坐标号，范围[1~15]
     * @param  [in] vel  速度百分比，范围[0~100]
     * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
     * @param  [in] ovl  速度缩放因子[0~100]/物理速度(mm/s)
     * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
     * @param  [in] blendMode 过渡方式；0-内切过渡；1-角点过渡
     * @param  [in] epos  扩展轴位置，单位mm
     * @param  [in] search  0-不焊丝寻位，1-焊丝寻位
     * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
     * @param  [in] offset_pos  位姿偏移量
     * @param  [in] oacc 加速度缩放因子[0-100]/物理加速度(mm/s2)
     * @param  [in] velAccParamMode 速度加速度参数模式；0-百分比；1-物理速度(mm/s)加速度(mm/s2)
     * @param  [in] overSpeedStrategy  超速处理策略，1-标准；2-超速时报错停止；3-自适应降速，默认为0
     * @param  [in] speedPercent  允许降速阈值百分比[0-100]，默认10%
     * @return  错误码
     */
        public int MoveL(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendR, int blendMode, ExaxisPos epos, int search, int offset_flag, DescPose offset_pos, float oacc, int velAccParamMode, int overSpeedStrategy = 0, int speedPercent = 10)
        {
            //log.LogInfo($"MoveL");
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = -1;
              
            
                // 超速保护开始
                if (overSpeedStrategy > 1)
                {
                    rtn = proxy.JointOverSpeedProtectStart(overSpeedStrategy, speedPercent);
                    if (log != null)
                    {
                        log.LogInfo($"JointOverSpeedProtectStart({overSpeedStrategy},{speedPercent}) : {rtn}");
                    }
                    if (rtn != 0)
                    {
                        return rtn;
                    }
                }

                // 构建与C++完全一致的参数数组
                object[] moveLParams = new object[33];
                moveLParams[0] = (double)joint_pos.jPos[0];  // 关键修改1：float->double
                moveLParams[1] = (double)joint_pos.jPos[1];
                moveLParams[2] = (double)joint_pos.jPos[2];
                moveLParams[3] = (double)joint_pos.jPos[3];
                moveLParams[4] = (double)joint_pos.jPos[4];
                moveLParams[5] = (double)joint_pos.jPos[5];
                moveLParams[6] = (double)desc_pos.tran.x;
                moveLParams[7] = (double)desc_pos.tran.y;
                moveLParams[8] = (double)desc_pos.tran.z;
                moveLParams[9] = (double)desc_pos.rpy.rx;
                moveLParams[10] = (double)desc_pos.rpy.ry;
                moveLParams[11] = (double)desc_pos.rpy.rz;
                moveLParams[12] = tool;
                moveLParams[13] = user;
                moveLParams[14] = (double)vel;    // 关键修改2：float->double
                moveLParams[15] = (double)acc;
                moveLParams[16] = (double)ovl;
                moveLParams[17] = (double)blendR;
                moveLParams[18] = blendMode;
                moveLParams[19] = (double)epos.ePos[0];
                moveLParams[20] = (double)epos.ePos[1];
                moveLParams[21] = (double)epos.ePos[2];
                moveLParams[22] = (double)epos.ePos[3];
                moveLParams[23] = search;
                moveLParams[24] = offset_flag;
                moveLParams[25] = (double)offset_pos.tran.x;
                moveLParams[26] = (double)offset_pos.tran.y;
                moveLParams[27] = (double)offset_pos.tran.z;
                moveLParams[28] = (double)offset_pos.rpy.rx;
                moveLParams[29] = (double)offset_pos.rpy.ry;
                moveLParams[30] = (double)offset_pos.rpy.rz;
                moveLParams[31] = (double)oacc; // 固定值
                moveLParams[32] = velAccParamMode;
                //object[] moveLParams1 =new object[1];
                //moveLParams1[0] = moveLParams;
                // 调用RPC
                rtn = proxy.MoveL(moveLParams);
               // log.LogInfo($"proxy MoveL completed with return code: {rtn}");
                //try
                //{
                //    rtn = proxy.MoveL(moveLParams);
                //    log.LogInfo($"proxy MoveL completed with return code: {rtn}");
                //}
                //catch (CookComputing.XmlRpc.XmlRpcFaultException ex)
                //{
                //    log.LogError($"XML-RPC Fault Exception in MoveL: FaultCode={ex.FaultCode}, FaultString={ex.FaultString}");
                //    // 根据错误码进行相应的错误处理
                //    return (int)RobotError.ERR_RPC_ERROR;
                //}
                //catch (System.Net.WebException ex)
                //{
                //    log.LogError($"Network Exception in MoveL: {ex.Message}");
                //    if (ex.Status == System.Net.WebExceptionStatus.ConnectFailure)
                //    {
                //        return (int)RobotError.ERR_RPC_ERROR;
                //    }
                //    return (int)RobotError.ERR_RPC_ERROR;
                //}
                //catch (System.Exception ex)
                //{
                //    log.LogError($"Unexpected Exception in MoveL: {ex.Message}");
                //    return (int)RobotError.ERR_RPC_ERROR;
                //}
                if (log != null)
                {
                    log.LogInfo($"MoveL called with {moveLParams.Length} parameters. Return: {rtn}");
                }

                // 超速保护结束
                if (overSpeedStrategy > 1)
                {
                    int protectEndRtn = proxy.JointOverSpeedProtectEnd();
                    if (log != null)
                    {
                        log.LogInfo($"JointOverSpeedProtectEnd() : {protectEndRtn}");
                    }
                    if (protectEndRtn != 0)
                    {
                        return protectEndRtn;
                    }
                }

                // 检查机器人状态
                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && rtn == 0)
                {
                    rtn = 14;
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError("RPC exception occurred");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
   * @brief  笛卡尔空间圆弧运动
   * @param  [in] joint_pos_p  路径点关节位置,单位deg
   * @param  [in] desc_pos_p   路径点笛卡尔位姿
   * @param  [in] ptool  工具坐标号，范围[1~15]
   * @param  [in] puser  工件坐标号，范围[1~15]
   * @param  [in] pvel  速度百分比，范围[0~100]
   * @param  [in] pacc  加速度百分比，范围[0~100],暂不开放
   * @param  [in] epos_p  扩展轴位置，单位mm
   * @param  [in] poffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
   * @param  [in] offset_pos_p  位姿偏移量
   * @param  [in] joint_pos_t  目标点关节位置,单位deg
   * @param  [in] desc_pos_t   目标点笛卡尔位姿
   * @param  [in] ttool  工具坐标号，范围[1~15]
   * @param  [in] tuser  工件坐标号，范围[1~15]
   * @param  [in] tvel  速度百分比，范围[0~100]
   * @param  [in] tacc  加速度百分比，范围[0~100],暂不开放
   * @param  [in] epos_t  扩展轴位置，单位mm
   * @param  [in] toffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
   * @param  [in] offset_pos_t  位姿偏移量
   * @param  [in] ovl  速度缩放因子[0~100]/物理速度(mm/s)
   * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
   * @param  [in] oacc 加速度缩放因子[0-100]/物理加速度(mm/s2)
   * @param  [in] velAccParamMode 速度加速度参数模式；0-百分比；1-物理速度(mm/s)加速度(mm/s2)
   * @return  错误码
   */
        public int MoveC(
            JointPos joint_pos_p, DescPose desc_pos_p, int ptool, int puser, float pvel, float pacc,
            ExaxisPos epos_p, int poffset_flag, DescPose offset_pos_p,
            JointPos joint_pos_t, DescPose desc_pos_t, int ttool, int tuser, float tvel, float tacc,
            ExaxisPos epos_t, int toffset_flag, DescPose offset_pos_t,
            float ovl, float blendR, float oacc, int velAccParamMode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                // 构建与C++完全一致的参数数组（共58个参数）
                object[] moveCParams = new object[58];

                // 路径点参数 (0-26)
                moveCParams[0] = joint_pos_p.jPos[0];
                moveCParams[1] = joint_pos_p.jPos[1];
                moveCParams[2] = joint_pos_p.jPos[2];
                moveCParams[3] = joint_pos_p.jPos[3];
                moveCParams[4] = joint_pos_p.jPos[4];
                moveCParams[5] = joint_pos_p.jPos[5];
                moveCParams[6] = desc_pos_p.tran.x;
                moveCParams[7] = desc_pos_p.tran.y;
                moveCParams[8] = desc_pos_p.tran.z;
                moveCParams[9] = desc_pos_p.rpy.rx;
                moveCParams[10] = desc_pos_p.rpy.ry;
                moveCParams[11] = desc_pos_p.rpy.rz;
                moveCParams[12] = ptool;
                moveCParams[13] = puser;
                moveCParams[14] = (double)pvel;
                moveCParams[15] = (double)pacc;
                moveCParams[16] = epos_p.ePos[0];
                moveCParams[17] = epos_p.ePos[1];
                moveCParams[18] = epos_p.ePos[2];
                moveCParams[19] = epos_p.ePos[3];
                moveCParams[20] = poffset_flag;
                moveCParams[21] = offset_pos_p.tran.x;
                moveCParams[22] = offset_pos_p.tran.y;
                moveCParams[23] = offset_pos_p.tran.z;
                moveCParams[24] = offset_pos_p.rpy.rx;
                moveCParams[25] = offset_pos_p.rpy.ry;
                moveCParams[26] = offset_pos_p.rpy.rz;

                // 目标点参数 (27-53)
                moveCParams[27] = joint_pos_t.jPos[0];
                moveCParams[28] = joint_pos_t.jPos[1];
                moveCParams[29] = joint_pos_t.jPos[2];
                moveCParams[30] = joint_pos_t.jPos[3];
                moveCParams[31] = joint_pos_t.jPos[4];
                moveCParams[32] = joint_pos_t.jPos[5];
                moveCParams[33] = desc_pos_t.tran.x;
                moveCParams[34] = desc_pos_t.tran.y;
                moveCParams[35] = desc_pos_t.tran.z;
                moveCParams[36] = desc_pos_t.rpy.rx;
                moveCParams[37] = desc_pos_t.rpy.ry;
                moveCParams[38] = desc_pos_t.rpy.rz;
                moveCParams[39] = ttool;
                moveCParams[40] = tuser;
                moveCParams[41] = (double)tvel;
                moveCParams[42] = (double)tacc;
                moveCParams[43] = epos_t.ePos[0];
                moveCParams[44] = epos_t.ePos[1];
                moveCParams[45] = epos_t.ePos[2];
                moveCParams[46] = epos_t.ePos[3];
                moveCParams[47] = toffset_flag;
                moveCParams[48] = offset_pos_t.tran.x;
                moveCParams[49] = offset_pos_t.tran.y;
                moveCParams[50] = offset_pos_t.tran.z;
                moveCParams[51] = offset_pos_t.rpy.rx;
                moveCParams[52] = offset_pos_t.rpy.ry;
                moveCParams[53] = offset_pos_t.rpy.rz;

                // 通用参数 (54-57)
                moveCParams[54] = (double)ovl;
                moveCParams[55] = (double)blendR;
                moveCParams[56] = (double)oacc;  // 固定值，与C++版本一致
                moveCParams[57] = velAccParamMode;
                object[] moveCParams1 = new object[1];
                moveCParams1[0] = moveCParams;
                // 调用RPC




         
                int rtn = proxy.MoveC(moveCParams);
  
                if (log != null)
                {
                    log.LogInfo($"MoveC called with {moveCParams.Length} parameters. Return: {rtn}");
                }

                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError("RPC exception occurred");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
     * @brief  笛卡尔空间直线运动(重载函数2 不需要输入blendMode)
     * @param  [in] desc_pos   目标笛卡尔位姿
     * @param  [in] tool  工具坐标号，范围[1~15]
     * @param  [in] user  工件坐标号，范围[1~15]
     * @param  [in] vel  速度百分比，范围[0~100]
     * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
     * @param  [in] ovl  速度缩放因子，范围[0~100]
     * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
     * @param  [in] blendMode 过渡方式；0-内切过渡；1-角点过渡
     * @param  [in] epos  扩展轴位置，单位mm
     * @param  [in] search  0-不焊丝寻位，1-焊丝寻位
     * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
     * @param  [in] offset_pos  位姿偏移量
     * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
     * @param  [in] velAccParamMode 速度加速度参数模式；0-百分比；1-物理速度(mm/s)加速度(mm/s2)
     * @param  [in] overSpeedStrategy  超速处理策略，1-标准；2-超速时报错停止；3-自适应降速，默认为0
     * @param  [in] speedPercent  允许降速阈值百分比[0-100]，默认10%
     * @return  错误码
     */
        public int MoveL(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendR, ExaxisPos epos, byte search, byte offset_flag, DescPose offset_pos, int velAccParamMode, int overSpeedStrategy = 0, int speedPercent = 10)
        {

            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }

            int errcode = MoveL(joint_pos, desc_pos, tool, user, vel, acc, ovl, blendR, 0, epos, search, offset_flag, offset_pos, ovl, velAccParamMode, overSpeedStrategy, speedPercent);
            return errcode;

        }
        /**
        * @brief  笛卡尔空间直线运动
        * @param  [in] desc_pos   目标笛卡尔位姿
        * @param  [in] tool  工具坐标号，范围[1~15]
        * @param  [in] user  工件坐标号，范围[1~15]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
        * @param  [in] blendMode 过渡方式；0-内切过渡；1-角点过渡
        * @param  [in] epos  扩展轴位置，单位mm
        * @param  [in] search  0-不焊丝寻位，1-焊丝寻位
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
        * @param  [in] overSpeedStrategy  超速处理策略，1-标准；2-超速时报错停止；3-自适应降速，默认为0
        * @param  [in] speedPercent  允许降速阈值百分比[0-100]，默认10%
        * @return  错误码
        */
        public int MoveL(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendR, float blendMode, ExaxisPos epos, byte search, byte offset_flag, DescPose offset_pos, int overSpeedStrategy = 0, int speedPercent = 10)
        {

            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }

            int errcode = MoveL(joint_pos, desc_pos, tool, user, vel, acc, ovl, blendR, 0, epos, search, offset_flag, offset_pos, ovl,0, overSpeedStrategy, speedPercent);
            return errcode;

        }
        /**
 *@brief  笛卡尔空间整圆运动
 *@param  [in] joint_pos_p  路径点1关节位置,单位deg
 *@param  [in] desc_pos_p   路径点1笛卡尔位姿
 *@param  [in] ptool  工具坐标号，范围[1~15]
 *@param  [in] puser  工件坐标号，范围[1~15]
 *@param  [in] pvel  速度百分比，范围[0~100]
 *@param  [in] pacc  加速度百分比，范围[0~100],暂不开放
 *@param  [in] epos_p  扩展轴位置，单位mm
 *@param  [in] joint_pos_t  路径点2关节位置,单位deg
 *@param  [in] desc_pos_t   路径点2笛卡尔位姿
 *@param  [in] ttool  工具坐标号，范围[1~15]
 *@param  [in] tuser  工件坐标号，范围[1~15]
 *@param  [in] tvel  速度百分比，范围[0~100]
 *@param  [in] tacc  加速度百分比，范围[0~100],暂不开放
 *@param  [in] epos_t  扩展轴位置，单位mm
 *@param  [in] ovl  速度缩放因子[0~100]/物理速度(mm/s)
 *@param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
 *@param  [in] offset_pos  位姿偏移量
 *@param  [in] oacc 加速度缩放因子[0-100]/物理加速度(mm/s2)
 *@param  [in] blendR -1：阻塞；0~1000：平滑半径
 *@param  [in] velAccParamMode 速度加速度参数模式；0-百分比；1-物理速度(mm/s)加速度(mm/s2)
 *@return  错误码
 */
        public int Circle(
      JointPos joint_pos_p, DescPose desc_pos_p, int ptool, int puser, float pvel, float pacc,
      ExaxisPos epos_p, JointPos joint_pos_t, DescPose desc_pos_t, int ttool, int tuser,
      float tvel, float tacc, ExaxisPos epos_t, float ovl, int offset_flag,
      DescPose offset_pos, double oacc, double blendR, int velAccParamMode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                // 构建与C++完全一致的参数数组（共51个参数）
                object[] circleParams = new object[51];

                // 路径点1参数 (0-19)
                circleParams[0] = joint_pos_p.jPos[0];
                circleParams[1] = joint_pos_p.jPos[1];
                circleParams[2] = joint_pos_p.jPos[2];
                circleParams[3] = joint_pos_p.jPos[3];
                circleParams[4] = joint_pos_p.jPos[4];
                circleParams[5] = joint_pos_p.jPos[5];
                circleParams[6] = desc_pos_p.tran.x;
                circleParams[7] = desc_pos_p.tran.y;
                circleParams[8] = desc_pos_p.tran.z;
                circleParams[9] = desc_pos_p.rpy.rx;
                circleParams[10] = desc_pos_p.rpy.ry;
                circleParams[11] = desc_pos_p.rpy.rz;
                circleParams[12] = ptool;
                circleParams[13] = puser;
                circleParams[14] = (double)pvel;
                circleParams[15] = (double)pacc;
                circleParams[16] = epos_p.ePos[0];
                circleParams[17] = epos_p.ePos[1];
                circleParams[18] = epos_p.ePos[2];
                circleParams[19] = epos_p.ePos[3];

                // 路径点2参数 (20-39)
                circleParams[20] = joint_pos_t.jPos[0];
                circleParams[21] = joint_pos_t.jPos[1];
                circleParams[22] = joint_pos_t.jPos[2];
                circleParams[23] = joint_pos_t.jPos[3];
                circleParams[24] = joint_pos_t.jPos[4];
                circleParams[25] = joint_pos_t.jPos[5];
                circleParams[26] = desc_pos_t.tran.x;
                circleParams[27] = desc_pos_t.tran.y;
                circleParams[28] = desc_pos_t.tran.z;
                circleParams[29] = desc_pos_t.rpy.rx;
                circleParams[30] = desc_pos_t.rpy.ry;
                circleParams[31] = desc_pos_t.rpy.rz;
                circleParams[32] = ttool;
                circleParams[33] = tuser;
                circleParams[34] = (double)tvel;
                circleParams[35] = (double)tacc;
                circleParams[36] = epos_t.ePos[0];
                circleParams[37] = epos_t.ePos[1];
                circleParams[38] = epos_t.ePos[2];
                circleParams[39] = epos_t.ePos[3];

                // 通用参数 (40-50)
                circleParams[40] = (double)ovl;
                circleParams[41] = (int)offset_flag;
                circleParams[42] = offset_pos.tran.x;
                circleParams[43] = offset_pos.tran.y;
                circleParams[44] = offset_pos.tran.z;
                circleParams[45] = offset_pos.rpy.rx;
                circleParams[46] = offset_pos.rpy.ry;
                circleParams[47] = offset_pos.rpy.rz;
                circleParams[48] = oacc;
                circleParams[49] = blendR;
                circleParams[50] = velAccParamMode;
                object[] circleParams1 = new object[1];
                circleParams1[0] = circleParams;
                // 调用RPC
                int rtn = proxy.Circle(circleParams);

                if (log != null)
                {
                    log.LogInfo($"Circle called with {circleParams.Length} parameters. Return: {rtn}");
                }

                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError("RPC exception occurred");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 笛卡尔空间螺旋线运动
        /// </summary>
        /// <param name="joint_pos">目标关节位置,单位deg</param>
        /// <param name="desc_pos">目标笛卡尔位姿</param>
        /// <param name="tool">工具坐标号，范围[1~15]</param>
        /// <param name="user">工件坐标号，范围[1~15]</param>
        /// <param name="vel">速度百分比，范围[0~100]</param>
        /// <param name="acc">加速度百分比，范围[0~100],暂不开放</param>
        /// <param name="epos">扩展轴位置，单位mm</param>
        /// <param name="ovl">速度缩放因子，范围[0~100]</param>
        /// <param name="offset_flag">0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移</param>
        /// <param name="offset_pos">位姿偏移量</param>
        /// <param name="spiral_param">螺旋参数</param>
        /// <returns>错误码</returns>
        public int NewSpiral(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, ExaxisPos epos, float ovl, byte offset_flag, DescPose offset_pos, SpiralParam spiral_param)
        {
      
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                // 创建包含所有参数的object数组，与C++代码中的param[0]对应
                object[] paramArray = new object[35];

                // 关节位置 (0-5)
                paramArray[0] = joint_pos.jPos[0];
                paramArray[1] = joint_pos.jPos[1];
                paramArray[2] = joint_pos.jPos[2];
                paramArray[3] = joint_pos.jPos[3];
                paramArray[4] = joint_pos.jPos[4];
                paramArray[5] = joint_pos.jPos[5];

                // 笛卡尔位姿 (6-11)
                paramArray[6] =desc_pos.tran.x;
                paramArray[7] = desc_pos.tran.y;
                paramArray[8] =desc_pos.tran.z;
                paramArray[9] = desc_pos.rpy.rx;
                paramArray[10] = desc_pos.rpy.ry;
                paramArray[11]= desc_pos.rpy.rz;

                // 工具和工件坐标 (12-13)
                paramArray[12] = tool;
                paramArray[13] = user;

                // 速度和加速度 (14-15)
                paramArray[14] = (double)vel;
                paramArray[15] = (double)acc;

                // 扩展轴位置 (16-19)
                paramArray[16] = epos.ePos[0];
                paramArray[17] = epos.ePos[1];
                paramArray[18] = epos.ePos[2];
                paramArray[19] =epos.ePos[3];

                // 速度缩放因子 (20)
                paramArray[20] = (double)ovl;

                // 偏移标志 (21)
                paramArray[21] = (int)offset_flag;

                // 偏移位姿 (22-27)
                paramArray[22] = offset_pos.tran.x;
                paramArray[23] = offset_pos.tran.y;
                paramArray[24] = offset_pos.tran.z;
                paramArray[25] = offset_pos.rpy.rx;
                paramArray[26] = offset_pos.rpy.ry;
                paramArray[27] =offset_pos.rpy.rz;

                // 螺旋参数 (28-34)
                paramArray[28] = (double)spiral_param.circle_num;
                paramArray[29] = (double)spiral_param.circle_angle;
                paramArray[30] = (double)spiral_param.rad_init;
                paramArray[31] = (double)spiral_param.rad_add;
                paramArray[32] = (double)spiral_param.rotaxis_add;
                paramArray[33] = (int)spiral_param.rot_direction;
                paramArray[34] = spiral_param.velAccMode;
                object[] paramArray1 = new object[1];

                paramArray1[0] = paramArray1;
   
                // 调用代理方法，传递整个object数组
                int rtn = proxy.NewSpiral(paramArray);
      

                if (log != null)
                {
                    log.LogInfo($"NewSpiral(" +
                        $"关节位置:[{paramArray[0]},{paramArray[1]},{paramArray[2]},{paramArray[3]},{paramArray[4]},{paramArray[5]}], " +
                        $"笛卡尔位姿:[{paramArray[6]},{paramArray[7]},{paramArray[8]},{paramArray[9]},{paramArray[10]},{paramArray[11]}], " +
                        $"工具:{paramArray[12]}, 工件:{paramArray[13]}, 速度:{paramArray[14]}, 加速度:{paramArray[15]}, " +
                        $"扩展轴:[{paramArray[16]},{paramArray[17]},{paramArray[18]},{paramArray[19]}], " +
                        $"速度缩放:{paramArray[20]}, 偏移标志:{paramArray[21]}, " +
                        $"偏移位姿:[{paramArray[22]},{paramArray[23]},{paramArray[24]},{paramArray[25]},{paramArray[26]},{paramArray[27]}], " +
                        $"螺旋参数:[圈数:{paramArray[28]},倾角:{paramArray[29]},初始半径:{paramArray[30]},半径增量:{paramArray[31]},转轴增量:{paramArray[32]},旋转方向:{paramArray[33]},速度模式:{paramArray[34]}] " +
                        $") : {rtn}");
                }
                return rtn;
            }
            catch
            {
                
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief  关节空间样条运动
         * @param  [in] joint_pos  目标关节位置,单位deg
         * @param  [in] desc_pos   目标笛卡尔位姿
         * @param  [in] tool  工具坐标号，范围[0~14]
         * @param  [in] user  工件坐标号，范围[0~14]
         * @param  [in] vel  速度百分比，范围[0~100]
         * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
         * @param  [in] ovl  速度缩放因子，范围[0~100]	
         * @return  错误码
         */
        public int SplinePTP(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] jointPos = joint_pos.jPos;
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                int rtn = proxy.SplinePTP(jointPos, descPos, tool, user, vel, acc, ovl);
                if (log != null)
                {
                    log.LogInfo($"SplinePTP({jointPos[0]},{jointPos[1]},{jointPos[2]},{jointPos[3]},{jointPos[4]},{jointPos[5]},{descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]},{tool},{user},{vel},{acc},{ovl} : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 关节扭矩控制开始
         * @param [in]  comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
         * @return  错误码
         */
        public int ServoJTStart(int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    int rtn = proxy.ServoJTStart();
                    log?.LogInfo($"ServoJTStart() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    string cmdStr = "ServoJTStart()";
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 1199,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoJTStart UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoJTStart invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief 关节扭矩控制开始
         * @param [in]  comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
         * @return  错误码
         */
        public int ServoJTEnd(int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    int rtn = proxy.ServoJTEnd();
                    log?.LogInfo($"ServoJTEnd() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    string cmdStr = "ServoJTEnd()";
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 1201,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoJTEnd UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoJTEnd invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  关节空间伺服模式运动
         * @param  [in] joint_pos  目标关节位置,单位deg
         * @param  [in] axisPos  外部轴位置,单位mm
         * @param  [in] acc  加速度百分比，范围[0~100],暂不开放，默认为0
         * @param  [in] vel  速度百分比，范围[0~100]，暂不开放，默认为0
         * @param  [in] cmdT  指令下发周期，单位s，建议范围[0.001~0.0016]
         * @param  [in] filterT 滤波时间，单位s，暂不开放，默认为0
         * @param  [in] gain  目标位置的比例放大器，暂不开放，默认为0
         * @param  [in] id servoJ指令ID,默认为0
         * @param[in] comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
         * @return  错误码
         */
        public int ServoJ(JointPos joint_pos, ExaxisPos axisPos, float acc, float vel, float cmdT, float filterT, float gain, int id = 0, int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    double[] jointPos = joint_pos.jPos;
                    double[] axis = axisPos.ePos;
                    object result = proxy.ServoJ(jointPos, axis, acc, vel, cmdT, filterT, gain, id);
                    // 兼容返回值：可能是数组(result[0]为错误码)或纯int
                    int rtn = ParseServoJResult(result);
                    log?.LogInfo($"ServoJ() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    // 格式化数组为字符串，保留3位小数
                    string jointStr = FormatDoubleArray(joint_pos.jPos, 3);
                    string axisStr = FormatDoubleArray(axisPos.ePos, 3);

                    // 构建命令字符串
                    string cmdStr = $"ServoJ({jointStr},{axisStr},{acc:F3},{vel:F3},{cmdT:F3},{filterT:F3},{gain:F3},{id})";

                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 376,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoJ UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoJ invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 关节空间伺服模式运动(支持多点位一次输入)
        * @param [in] joint_pos 目标关节位置集合(最多支持10组),单位deg
        * @param [in] axisPos 外部轴位置,单位mm
        * @param [in] acc 加速度百分比，范围[0~100],暂不开放，默认为0
        * @param [in] vel 速度百分比，范围[0~100]，暂不开放，默认为0
        * @param [in] cmdT 指令下发周期，单位s，建议范围[0.001~0.0016]
        * @param [in] filterT 滤波时间，单位s，暂不开放，默认为0
        * @param [in] gain 目标位置的比例放大器，暂不开放，默认为0
        * @param [out] servoJCmdCount ServoJ指令点位计数[0-10000]
        * @param [in] id servoJ指令ID,默认为0
        * @param [in] comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
        * @return 错误码
        */
        public int ServoJ(List<JointPos> joint_pos, ExaxisPos axisPos, float acc, float vel, float cmdT, float filterT, float gain, ref int servoJCmdCount, int id = 0, int comType = 0)
        {
            if (joint_pos == null || joint_pos.Count == 0 || joint_pos.Count > 10)
            {
                log?.LogError($"ServoJ point num invalid: {joint_pos?.Count}");
                return (int)RobotError.ERR_PARAM_NUM;
            }
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    double[] jointPos = new double[joint_pos.Count * 6];
                    for (int i = 0; i < joint_pos.Count; i++)
                    {
                        Array.Copy(joint_pos[i].jPos, 0, jointPos, i * 6, 6);
                    }
                    double[] axis = axisPos.ePos;
                    object result = proxy.ServoJ(jointPos, axis, acc, vel, cmdT, filterT, gain, id);

                    if (result != null && result.GetType().Name == "Int32[]")
                    {
                        int[] arr = (int[])result;
                        if (arr.Length > 0)
                        {
                            servoJCmdCount = arr.Length > 1 ? arr[1] : 0;
                            log?.LogInfo($"ServoJ() count : {servoJCmdCount}");
                            return arr[0];
                        }
                    }
                    return Convert.ToInt32(result);
                }
                else if (comType == 1)
                {
                    // 多点位拼接：{j1..j6},{j1..j6},...
                    StringBuilder jointSb = new StringBuilder();
                    for (int i = 0; i < joint_pos.Count; i++)
                    {
                        if (i > 0)
                            jointSb.Append(",");
                        jointSb.Append(FormatDoubleArray(joint_pos[i].jPos, 3));
                    }
                    string axisStr = FormatDoubleArray(axisPos.ePos, 3);

                    string cmdStr = $"ServoJ({jointSb},{axisStr},{acc:F3},{vel:F3},{cmdT:F3},{filterT:F3},{gain:F3},{id})";

                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 376,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoJ UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoJ invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 解析 ServoJ 返回值，兼容纯int和Int32[]两种返回类型
        /// </summary>
        private int ParseServoJResult(object result)
        {
            if (result != null && result.GetType().Name == "Int32[]")
            {
                int[] arr = (int[])result;
                if (arr.Length > 0)
                {
                    return arr[0];
                }
            }
            return Convert.ToInt32(result);
        }

        /**
        * @brief  笛卡尔空间伺服模式运动
        * @param  [in]  mode  0-绝对运动(基坐标系)，1-增量运动(基坐标系)，2-增量运动(工具坐标系)
        * @param  [in]  desc_pos  目标笛卡尔位姿或位姿增量
        * @param  [in]  exaxis  扩展轴位置
        * @param  [in]  pos_gain  位姿增量比例系数，仅在增量运动下生效，范围[0~1]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放，默认为0
        * @param  [in] vel  速度百分比，范围[0~100]，暂不开放，默认为0
        * @param  [in] cmdT  指令下发周期，单位s，建议范围[0.001~0.016]
        * @param  [in] filterT 滤波时间，单位s，暂不开放，默认为0
        * @param  [in] gain  目标位置的比例放大器，暂不开放，默认为0
        * @return  错误码
        */
        public int ServoCart(int mode, DescPose desc_pose, ExaxisPos exaxis, double[] pos_gain, double acc, double vel, double cmdT, double filterT, double gain)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                double[] descPos = new double[6] {
            desc_pose.tran.x,
            desc_pose.tran.y,
            desc_pose.tran.z,
            desc_pose.rpy.rx,
            desc_pose.rpy.ry,
            desc_pose.rpy.rz
        };

                double[] exaxisPos = new double[4] {
            exaxis.ePos[0],
            exaxis.ePos[1],
            exaxis.ePos[2],
            exaxis.ePos[3]
        };

   
                int rtn = proxy.ServoCart(mode, descPos, pos_gain, exaxisPos, acc, vel, cmdT, filterT, gain);

                if (log != null)
                {
                    log.LogInfo($"ServoCart({mode}," +
                               $"{descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]}," +
                               $"{pos_gain[0]},{pos_gain[1]},{pos_gain[2]},{pos_gain[3]},{pos_gain[4]},{pos_gain[5]}," +
                               $"{exaxisPos[0]},{exaxisPos[1]},{exaxisPos[2]},{exaxisPos[3]}," +
                               $"{acc},{vel},{cmdT},{filterT},{gain} : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  笛卡尔空间点到点运动
         * @param  [in]  desc_pos  目标笛卡尔位姿或位姿增量
         * @param  [in] tool  工具坐标号，范围[0~14]
         * @param  [in] user  工件坐标号，范围[0~14]
         * @param  [in] vel  速度百分比，范围[0~100]
         * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
         * @param  [in] ovl  速度缩放因子，范围[0~100]
         * @param  [in] blendT [-1.0]-运动到位(阻塞)，[0~500.0]-平滑时间(非阻塞)，单位ms	
         * @param  [in] config  关节空间配置，[-1]-参考当前关节位置解算，[0~7]-参考特定关节空间配置解算，默认为-1	 
         * @return  错误码
         */
        public int MoveCart(DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendT, int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                int rtn = proxy.MoveCart(descPos, tool, user, vel, acc, ovl, blendT, config);
                if (log != null)
                {
                    log.LogInfo($"MoveCart({descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]},{tool},{user},{vel},{acc},{ovl},{blendT},{config} : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  样条运动开始
         * @return  错误码
         */
        public int SplineStart()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.SplineStart();
                if (log != null)
                {
                    log.LogInfo($"SplineStart({rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

       
        /**
        * @brief 新样条指令点
        * @param  [in] joint_pos  目标关节位置,单位deg
        * @param  [in] desc_pos   目标笛卡尔位姿
        * @param  [in] tool  工具坐标号，范围[0~14]
        * @param  [in] user  工件坐标号，范围[0~14]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
        * @param  [in] lastFlag 是否为最后一个点，0-否，1-是
        * @return  错误码
        */
        public int NewSplinePoint(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendR, int lastFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] jointPos = joint_pos.jPos;
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                int rtn = proxy.NewSplinePoint(jointPos, descPos, tool, user, vel, acc, ovl, blendR, lastFlag);
                if (log != null)
                {
                    log.LogInfo($"NewSplinePoint({jointPos[0]},{jointPos[1]},{jointPos[2]},{jointPos[3]},{jointPos[4]},{jointPos[5]},{descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]}," +
                        $"{tool},{user},{vel},{acc},{ovl},{blendR},{lastFlag} : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
         * @brief  样条运动结束
         * @return  错误码
         */
        public int SplineEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SplineEnd();
                if (log != null)
                {
                    log.LogInfo($"SplineEnd() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 新样条运动开始
         * @param  [in] type   0-圆弧过渡，1-给定点位为路径点
         * @param  [in] averageTime  全局平均衔接时间(ms)(10 ~  )，默认2000
         * @return  错误码
         */
        public int NewSplineStart(int type, int averageTime = 2000)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.NewSplineStart(type, averageTime);
                if (log != null)
                {
                    log.LogInfo($"NewSplineStart() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        
        /**
        * @brief  UDP扩展轴与机器人关节运动同步运动
        * @param  [in] jopublic int_pos  目标关节位置,单位deg
        * @param  [in] desc_pos   目标笛卡尔位姿
        * @param  [in] tool  工具坐标号，范围[0~14]
        * @param  [in] user  工件坐标号，范围[0~14]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] epos  扩展轴位置，单位mm
        * @param  [in] blendT [-1.0]-运动到位(阻塞)，[0~500.0]-平滑时间(非阻塞)，单位ms
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @return  错误码
        */
        public int ExtAxisSyncMoveJ(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, ExaxisPos epos, float blendT, byte offset_flag, DescPose offset_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] joint = joint_pos.jPos;
                double[] desc = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                double[] offect = new double[6] { offset_pos.tran.x, offset_pos.tran.y, offset_pos.tran.z, offset_pos.rpy.rx, offset_pos.rpy.ry, offset_pos.rpy.rz };
                int rtn = 0;
                rtn = proxy.ExtAxisMoveJ(1, epos.ePos[0], epos.ePos[1], epos.ePos[2], epos.ePos[3], ovl, blendT);
                if (rtn != 0)
                {
                    if (log != null)
                    {
                        log.LogInfo($"ExtAxisSyncMoveJ({joint[0]},{joint[1]},{joint[2]},{joint[3]},{joint[4]},{joint[5]},{desc[0]},{desc[1]},{desc[2]},{desc[3]},{desc[4]},{desc[5]},{tool},{user},{vel},{acc},{ovl}," +
                            $"{epos.ePos[0]},{epos.ePos[1]},{epos.ePos[2]},{epos.ePos[3]},{blendT},{offset_flag},{offect[0]},{offect[1]},{offect[2]},{offect[3]},{offect[4]},{offect[5]}) : {rtn}");
                    }
                    return rtn;
                }
                rtn = proxy.MoveJ(joint, desc, tool, user, vel, acc, ovl, epos.ePos, blendT, offset_flag, offect);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisSyncMoveJ({joint[0]},{joint[1]},{joint[2]},{joint[3]},{joint[4]},{joint[5]},{desc[0]},{desc[1]},{desc[2]},{desc[3]},{desc[4]},{desc[5]},{tool},{user},{vel},{acc},{ovl}," +
                        $"{epos.ePos[0]},{epos.ePos[1]},{epos.ePos[2]},{epos.ePos[3]},{blendT},{offset_flag},{offect[0]},{offect[1]},{offect[2]},{offect[3]},{offect[4]},{offect[5]}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
         * @brief 新样条运动结束
         * @return  错误码
         */
        public int NewSplineEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.NewSplineEnd();
                if (log != null)
                {
                    log.LogInfo($"NewSplineEnd() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 通过 TCP 8080 发送自定义指令帧（mTLS 模式下自动经加密通道）
         * @param frame 完整指令帧，如 "/f/bIII52III236III7IIIMode(0)III/b/f"
         * @return 错误码
         */
        public int SendTCPFrame(string frame)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            while (is_sendcmd == true) /* 等上一条指令发完 */
            {
                Thread.Sleep(10);
            }
            g_sendbuf = frame;
            is_sendcmd = true;
            return 0;
        }

        /**
         * @brief 终止运动
         * @return  错误码
         */
        public int StopMotion()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            while (is_sendcmd == true) //说明当前正在处理上一条指令
            {
                Thread.Sleep(10);
            }

            g_sendbuf = $"/f/bIII44III102III4IIISTOPIII/b/f";
            is_sendcmd = true;
            if (log != null)
            {
                log.LogInfo($"StopMotion() : {g_sock_com_err}");
            }
            return 0;

        }

        /**
         * @brief 暂停运动
         * @return  错误码
         */
        public int PauseMotion()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            while (is_sendcmd == true) //说明当前正在处理上一条指令
            {
                Thread.Sleep(10);
            }

            g_sendbuf = $"/f/bIII{PauseMotionCnt}III103III5IIIPAUSEIII/b/f";
            PauseMotionCnt++;
            is_sendcmd = true;
            if (log != null)
            {
                log.LogInfo($"PauseMotion() : {g_sock_com_err}");
            }
            return 0;
        }

        /**
         * @brief 恢复运动
         * @return  错误码
         */
        public int ResumeMotion()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            while (is_sendcmd == true) //说明当前正在处理上一条指令
            {
                Thread.Sleep(10);
            }

            g_sendbuf = $"/f/bIII{ResumeMotionCnt}III104III6IIIRESUMEIII/b/f";
            ResumeMotionCnt++;
            is_sendcmd = true;
            if (log != null)
            {
                log.LogInfo($"ResumeMotion() : {g_sock_com_err}");
            }
            return 0;
        }

        /**
         * @brief  点位整体偏移开始
         * @param  [in]  flag  0-基坐标系下/工件坐标系下偏移，2-工具坐标系下偏移
         * @param  [in] offset_pos  位姿偏移量
         * @return  错误码
         */
        public int PointsOffsetEnable(int flag, DescPose offset_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] offectPos = new double[6] { offset_pos.tran.x, offset_pos.tran.y, offset_pos.tran.z, offset_pos.rpy.rx, offset_pos.rpy.ry, offset_pos.rpy.rz };
                int rtn = proxy.PointsOffsetEnable(flag, offectPos);
                if (log != null)
                {
                    log.LogInfo($"PointsOffsetEnable({flag},{offectPos[0]},{offectPos[1]},{offectPos[2]},{offectPos[3]},{offectPos[4]},{offectPos[5]} : {rtn}");
                }
                return rtn;
            }
            catch
            {

                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  点位整体偏移结束
         * @return  错误码
         */
        public int PointsOffsetDisable()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PointsOffsetDisable();
                if (log != null)
                {
                    log.LogInfo($"PointsOffsetDisable() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置控制箱数字量输出
         * @param  [in] id  io编号，范围[0~15]
         * @param  [in] status 0-关，1-开
         * @param  [in] smooth 0-不平滑， 1-平滑
         * @param  [in] block  0-阻塞，1-非阻塞
         * @return  错误码
         */
        public int SetDO(int id, byte status, byte smooth, byte block)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetDO(id, status, smooth, block);
                if (log != null)
                {
                    log.LogInfo($"SetDO({id},{status},{smooth},{block}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置工具数字量输出
         * @param  [in] id  io编号，范围[0~1]
         * @param  [in] status 0-关，1-开
         * @param  [in] smooth 0-不平滑， 1-平滑
         * @param  [in] block  0-阻塞，1-非阻塞
         * @return  错误码
         */
        public int SetToolDO(int id, byte status, byte smooth, byte block)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetToolDO(id, status, smooth, block);
                if (log != null)
                {
                    log.LogInfo($"SetToolDO({id},{status},{smooth},{block}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置控制箱模拟量输出
         * @param  [in] id  io编号，范围[0~1]
         * @param  [in] value 电流或电压值百分比，范围[0~100]对应电流值[0~20mA]或电压[0~10V]
         * @param  [in] block  0-阻塞，1-非阻塞
         * @return  错误码
         */
        public int SetAO(int id, float value, byte block)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetAO(id, value * 40.95, block);
                if (log != null)
                {
                    log.LogInfo($"SetAO({id},{value},{block}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置工具模拟量输出
         * @param  [in] id  io编号，范围[0]
         * @param  [in] value 电流或电压值百分比，范围[0~100]对应电流值[0~20mA]或电压[0~10V]
         * @param  [in] block  0-阻塞，1-非阻塞
         * @return  错误码
         */
        public int SetToolAO(int id, float value, byte block)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetToolAO(id, value * 40.95, block);
                if (log != null)
                {
                    log.LogInfo($"SetToolAO({id},{value},{block}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取控制箱数字量输入
         * @param  [in] id  io编号，范围[0~15]
         * @param  [in] block  0-阻塞，1-非阻塞
         * @param  [out] level  0-低电平，1-高电平
         * @return  错误码
         */
        public int GetDI(int id, byte block, ref byte level)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            int errcode = 0;
            try
            {
                if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
                {
                    if (id >= 0 && id < 8)
                    {
                        level = (byte)((robot_state_pkg.cl_dgt_input_l & (0x01 << id)) >> id);
                    }
                    else if (id >= 8 && id < 16)
                    {
                        id -= 8;
                        level = (byte)((robot_state_pkg.cl_dgt_input_h & (0x01 << id)) >> id);
                    }
                    else
                    {
                        level = 0;
                        errcode = -1;
                    }
                }
                else
                {
                    errcode = g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogInfo($"GetDI({id},{block},ref {level}) : {errcode}");
                }
                return errcode;
            }
            catch
            {
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取工具数字量输入
         * @param  [in] id  io编号，范围[0~1]
         * @param  [in] block  0-阻塞，1-非阻塞
         * @param  [out] level  0-低电平，1-高电平
         * @return  错误码
         */
        public int GetToolDI(int id, byte block, ref byte level)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int errcode = 0;

                if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
                {
                    if (id >= 0 && id < 2)
                    {
                        id += 1;
                        level = (byte)((robot_state_pkg.tl_dgt_input_l & (0x01 << id)) >> id);
                    }
                    else
                    {
                        level = 0;
                        errcode = -1;
                    }
                }
                else
                {
                    errcode = g_sock_com_err;
                }

                if (log != null)
                {
                    log.LogInfo($"GetToolDI({id},{block},ref {level}) : {errcode}");
                }
                return errcode;
            }
            catch
            {
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待控制箱数字量输入
         * @param  [in] id  io编号，范围[0~15]
         * @param  [in]  status 0-关，1-开
         * @param  [in]  max_time  最大等待时间，单位ms
         * @param  [in]  opt  超时后策略，0-程序停止并提示超时，1-忽略超时提示程序继续执行，2-一直等待
         * @return  错误码
         */
        public int WaitDI(int id, byte status, int max_time, int opt)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WaitDI(id, status, max_time, opt);
                if (log != null)
                {
                    log.LogInfo($"WaitDI({id},{status},{max_time},{opt}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
	        	return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待控制箱多路数字量输入
         * @param  [in] mode 0-多路与，1-多路或
         * @param  [in] id  io编号，bit0~bit7对应DI0~DI7，bit8~bit15对应CI0~CI7
         * @param  [in]  status 0-关，1-开
         * @param  [in]  max_time  最大等待时间，单位ms
         * @param  [in]  opt  超时后策略，0-程序停止并提示超时，1-忽略超时提示程序继续执行，2-一直等待
         * @return  错误码
         */
        public int WaitMultiDI(int mode, int id, int status, int max_time, int opt)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WaitMultiDI(mode, id, status, max_time, opt);
                if (log != null)
                {
                    log.LogInfo($"WaitMultiDI({id},{status},{max_time},{opt}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 等待工具数字量输入
         * @param  [in] id  io编号，范围[0~1]
         * @param  [in]  status 0-关，1-开
         * @param  [in]  max_time  最大等待时间，单位ms
         * @param  [in]  opt  超时后策略，0-程序停止并提示超时，1-忽略超时提示程序继续执行，2-一直等待
         * @return  错误码
         */
        public int WaitToolDI(int id, byte status, int max_time, int opt)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WaitToolDI(id + 1, status, max_time, opt);
                if (log != null)
                {
                    log.LogInfo($"WaitToolDI({id},{status},{max_time},{opt}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取控制箱模拟量输入
         * @param  [in] id  io编号，范围[0~1]
         * @param  [in] block  0-阻塞，1-非阻塞
         * @param  [out] persent  输入电流或电压值百分比，范围[0~100]对应电流值[0~20mS]或电压[0~10V]
         * @return  错误码
         */
        public int GetAI(int id, byte block, ref float persent)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int errcode = 0;

                if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
                {
                    if (id >= 0 && id < 2)
                    {
                        persent = (float)(robot_state_pkg.cl_analog_input[id] / 40.95);
                    }
                    else
                    {
                        persent = 0;
                        errcode = -1;
                    }
                }
                else
                {
                    errcode = g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogInfo($"GetAI({id},{block},ref {persent}) : {errcode}");
                }
                return errcode;
            }
            catch
            {
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取工具模拟量输入
         * @param  [in] id  io编号，范围[0]
         * @param  [in] block  0-阻塞，1-非阻塞
         * @param  [out] persent  输入电流或电压值百分比，范围[0~100]对应电流值[0~20mS]或电压[0~10V]
         * @return  错误码
         */
        public int GetToolAI(int id, byte block, ref float persent)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int errcode = 0;

                if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
                {
                    persent = (float)(robot_state_pkg.tl_anglog_input / 40.95);
                }
                else
                {
                    errcode = g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogInfo($"GetToolAI({id},{block},ref {persent}) : {errcode}");
                }
                return errcode;
            }
            catch
            {
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 获取机器人末端点记录按钮状态
         * @param [out] state 按钮状态，0-按下，1-松开
         * @return 错误码
         */
        public int GetAxlePointRecordBtnState(ref byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                state = (byte)((robot_state_pkg.tl_dgt_input_l & 0x10) >> 4);
            }
            else
            {
                errcode = g_sock_com_err;
            }

            if (log != null)
            {
                log.LogInfo($"GetAxlePointRecordBtnState(ref {state}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief 获取机器人末端DO输出状态
         * @param [out] do_state DO输出状态，do0~do1对应bit1~bit2,从bit0开始
         * @return 错误码
         */
        public int GetToolDO(ref byte do_state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                do_state = robot_state_pkg.tl_dgt_output_l;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetToolDO(ref {do_state}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief 获取机器人控制器DO输出状态
         * @param [out] do_state_h DO输出状态，co0~co7对应bit0~bit7
         * @param [out] do_state_l DO输出状态，do0~do7对应bit0~bit7
         * @return 错误码
         */
        public int GetDO(ref int do_state_h, ref int do_state_l)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                do_state_h = robot_state_pkg.cl_dgt_output_h;
                do_state_l = robot_state_pkg.cl_dgt_output_l;
            }
            else
            {
                errcode = g_sock_com_err;
            }

            if (log != null)
            {
                log.LogInfo($"GetDO(ref {do_state_h}, ref {do_state_l}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief 等待控制箱模拟量输入
         * @param  [in] id  io编号，范围[0~1]
         * @param  [in]  sign 0-大于，1-小于
         * @param  [in]  value 输入电流或电压值百分比，范围[0~100]对应电流值[0~20mS]或电压[0~10V]
         * @param  [in]  max_time  最大等待时间，单位ms
         * @param  [in]  opt  超时后策略，0-程序停止并提示超时，1-忽略超时提示程序继续执行，2-一直等待
         * @return  错误码
         */
        public int WaitAI(int id, int sign, float value, int max_time, int opt)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WaitAI(id, sign, value * 40.95, max_time, opt);
                if (log != null)
                {
                    log.LogInfo($"WaitAI({id},{sign},{id},{value},{max_time},{opt}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待工具模拟量输入
         * @param  [in] id  io编号，范围[0]
         * @param  [in]  sign 0-大于，1-小于
         * @param  [in]  value 输入电流或电压值百分比，范围[0~100]对应电流值[0~20mS]或电压[0~10V]
         * @param  [in]  max_time  最大等待时间，单位ms
         * @param  [in]  opt  超时后策略，0-程序停止并提示超时，1-忽略超时提示程序继续执行，2-一直等待
         * @return  错误码
         */
        public int WaitToolAI(int id, int sign, float value, int max_time, int opt)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WaitToolAI(id, sign, value * 40.95, max_time, opt);
                if (log != null)
                {
                    log.LogInfo($"WaitToolAI({id},{sign},{id},{value},{max_time},{opt}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置全局速度
         * @param  [in]  vel  速度百分比，范围[0~100]
         * @return  错误码
         */
        public int SetSpeed(int vel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetSpeed(vel);
                if (log != null)
                {
                    log.LogInfo($"SetSpeed({vel}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置系统变量值
         * @param  [in]  id  变量编号，范围[1~20]
         * @param  [in]  value 变量值
         * @return  错误码
         */
        public int SetSysVarValue(int id, double value)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetSysVarValue(id, value);
                if (log != null)
                {
                    log.LogInfo($"SetSysVarValue({id},{value}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置工具参考点-六点法
         * @param [in] point_num 点编号,范围[1~6] 
         * @return 错误码
         */
        public int SetToolPoint(int point_num)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetToolPoint(point_num);
                if (log != null)
                {
                    log.LogInfo($"SetToolPoint({point_num}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  计算工具坐标系
         * @param [out] tcp_pose 工具坐标系
         * @return 错误码
         */
        public int ComputeTool(ref DescPose tcp_pose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                object[] result = proxy.ComputeTool();
                if ((int)result[0] == 0)
                {
                    tcp_pose.tran.x = (double)result[1];
                    tcp_pose.tran.y = (double)result[2];
                    tcp_pose.tran.z = (double)result[3];
                    tcp_pose.rpy.rx = (double)result[4];
                    tcp_pose.rpy.ry = (double)result[5];
                    tcp_pose.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputeTool(ref {tcp_pose.tran.x},ref {tcp_pose.tran.y},ref {tcp_pose.tran.z},ref {tcp_pose.rpy.rx},ref {tcp_pose.rpy.ry},ref {tcp_pose.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置工具参考点-四点法
         * @param [in] point_num 点编号,范围[1~4] 
         * @return 错误码
         */
        public int SetTcp4RefPoint(int point_num)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTcp4RefPoint(point_num);
                if (log != null)
                {
                    log.LogInfo($"SetTcp4RefPoint({point_num}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  计算工具坐标系
         * @param [out] tcp_pose 工具坐标系
         * @return 错误码
         */
        public int ComputeTcp4(ref DescPose tcp_pose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                object[] result = proxy.ComputeTcp4();
                if ((int)result[0] == 0)
                {
                    tcp_pose.tran.x = (double)result[1];
                    tcp_pose.tran.y = (double)result[2];
                    tcp_pose.tran.z = (double)result[3];
                    tcp_pose.rpy.rx = (double)result[4];
                    tcp_pose.rpy.ry = (double)result[5];
                    tcp_pose.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputeTcp4(ref {tcp_pose.tran.x},ref {tcp_pose.tran.y},ref {tcp_pose.tran.z},ref {tcp_pose.rpy.rx},ref {tcp_pose.rpy.ry},ref {tcp_pose.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置工具坐标系
         * @param  [in] id 坐标系编号，范围[0~14]
         * @param  [in] coord  工具中心点相对于末端法兰中心位姿
         * @param  [in] type  0-工具坐标系，1-传感器坐标系
         * @param  [in] install 安装位置，0-机器人末端，1-机器人外部
         * param   [in] toolID 工具ID
         * @param  [in] loadNum 负载编号
         * @return  错误码
         */
        public int SetToolCoord(int id, DescPose coord, int type, int install, int toolID, int loadNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descCoord = new double[6] { coord.tran.x, coord.tran.y, coord.tran.z, coord.rpy.rx, coord.rpy.ry, coord.rpy.rz };
                int rtn = proxy.SetToolCoord(id, descCoord, type, install, toolID, loadNum);
                if (log != null)
                {
                    log.LogInfo($"SetToolCoord({id},{descCoord[0]},{descCoord[1]},{descCoord[2]},{descCoord[3]},{descCoord[4]},{descCoord[5]},{type},{install},{toolID},{loadNum}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置工具坐标系列表
         * @param  [in] id 坐标系编号，范围[1~15]
         * @param  [in] coord  工具中心点相对于末端法兰中心位姿
         * @param  [in] type  0-工具坐标系，1-传感器坐标系
         * @param  [in] install 安装位置，0-机器人末端，1-机器人外部
         * @param  [in] loadNum 负载编号
         * @return  错误码
         */
        public int SetToolList(int id, DescPose coord, int type, int install, int loadNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descCoord = new double[6] { coord.tran.x, coord.tran.y, coord.tran.z, coord.rpy.rx, coord.rpy.ry, coord.rpy.rz };
                int rtn = proxy.SetToolList(id, descCoord, type, install, loadNum);
                if (log != null)
                {
                    log.LogInfo($"SetToolList({id},{descCoord[0]},{descCoord[1]},{descCoord[2]},{descCoord[3]},{descCoord[4]},{descCoord[5]},{type},{install},{loadNum}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief 设置外部工具参考点-三点法
         * @param [in] point_num 点编号,范围[1~3] 
         * @return 错误码
         */
        public int SetExTCPPoint(int point_num)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetExTCPPoint(point_num);
                if (log != null)
                {
                    log.LogInfo($"SetExTCPPoint({point_num}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  计算外部工具坐标系-三点法
         * @param [out] tcp_pose 外部工具坐标系
         * @return 错误码
         */
        public int ComputeExTCF(ref DescPose tcp_pose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                object[] result = proxy.ComputeExTCF();
                if ((int)result[0] == 0)
                {
                    tcp_pose.tran.x = (double)result[1];
                    tcp_pose.tran.y = (double)result[2];
                    tcp_pose.tran.z = (double)result[3];
                    tcp_pose.rpy.rx = (double)result[4];
                    tcp_pose.rpy.ry = (double)result[5];
                    tcp_pose.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputeExTCF(ref {tcp_pose.tran.x},ref {tcp_pose.tran.y},ref {tcp_pose.tran.z},ref {tcp_pose.rpy.rx},ref {tcp_pose.rpy.ry},ref {tcp_pose.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取8组逆解
         * @param [in] tcp_pose 笛卡尔位姿 
         * @param [in] tool 工具坐标系
         * @param [in] workpiece 工件坐标系
         * @param [in] exPos 扩展轴位置
         * @param [out] jPos 输出8组关节角度
         * @return 错误码
         */
        public int TCFToAllJoint( DescPose tcp_pose, int tool, int workpiece, ExaxisPos exPos , ref JointPos[] jPos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] joint_Pos = new double[6] { tcp_pose.tran.x, tcp_pose.tran.y, tcp_pose.tran.z, tcp_pose.rpy.rx, tcp_pose.rpy.ry, tcp_pose.rpy.rz };

                double[] ex_Pos = new double[4] { exPos.ePos[0], exPos.ePos[1], exPos.ePos[2], exPos.ePos[3] };
                object[] result = proxy.TCFToAllJoint(joint_Pos,  tool,  workpiece, ex_Pos);
                if ((int)result[0] == 0)
                {
                    string paramStr = (string)result[1];
                    string[] parS = paramStr.Split(',');
                    if (parS.Length != 48)
                    {
                        log?.LogError($"TCFToAllJoint size fail, expected 48 but got {parS.Length}");
                        return -1;
                    }

                    for (int i = 0; i < 8; i++)
                    {
                        // 取第 i 组6个关节角度
                        jPos[i].jPos[0] = double.Parse(parS[i * 6 + 0]);
                        jPos[i].jPos[1] = double.Parse(parS[i * 6 + 1]);
                        jPos[i].jPos[2] = double.Parse(parS[i * 6 + 2]);
                        jPos[i].jPos[3] = double.Parse(parS[i * 6 + 3]);
                        jPos[i].jPos[4] = double.Parse(parS[i * 6 + 4]);
                        jPos[i].jPos[5] = double.Parse(parS[i * 6 + 5]);
                    }

                }
                if (log != null)
                {
                    log.LogInfo($"TCFToAllJoint(tcp_pose: [{tcp_pose.tran.x}, {tcp_pose.tran.y}, {tcp_pose.tran.z}, {tcp_pose.rpy.rx}, {tcp_pose.rpy.ry}, {tcp_pose.rpy.rz}], " +
                                $"tool: {tool}, workpiece: {workpiece}, " +
                                $"exPos: [{exPos.ePos[0]}, {exPos.ePos[1]}, {exPos.ePos[2]}, {exPos.ePos[3]}]) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        

        /**
         * @brief  设置外部工具坐标系
         * @param  [in] id 坐标系编号，20-39对应外部工具坐标系0-19
         * @param  [in] etcp  工具中心点相对末端法兰中心位姿
         * @param  [in] etool  待定
         * @return  错误码
         */
        public int SetExToolCoord(int id, DescPose etcp, DescPose etool)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descEtcp = new double[6] { etcp.tran.x, etcp.tran.y, etcp.tran.z, etcp.rpy.rx, etcp.rpy.ry, etcp.rpy.rz };
                double[] descEtool = new double[6] { etool.tran.x, etool.tran.y, etool.tran.z, etool.rpy.rx, etool.rpy.ry, etool.rpy.rz };
                int rtn = proxy.SetExToolCoord(id, descEtcp, descEtool);
                if (log != null)
                {
                    log.LogInfo($"SetExToolCoord({id},{descEtcp[0]},{descEtcp[1]},{descEtcp[2]},{descEtcp[3]},{descEtcp[4]},{descEtcp[5]},{descEtool[0]},{descEtool[1]},{descEtool[2]},{descEtool[3]},{descEtool[4]},{descEtool[5]}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置外部工具坐标系列表
         * @param  [in] id 坐标系编号，20-39对应外部工具坐标系0-19
         * @param  [in] etcp  工具中心点相对末端法兰中心位姿
         * @param  [in] etool  待定
         * @return  错误码
         */
        public int SetExToolList(int id, DescPose etcp, DescPose etool)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descEtcp = new double[6] { etcp.tran.x, etcp.tran.y, etcp.tran.z, etcp.rpy.rx, etcp.rpy.ry, etcp.rpy.rz };
                double[] descEtool = new double[6] { etool.tran.x, etool.tran.y, etool.tran.z, etool.rpy.rx, etool.rpy.ry, etool.rpy.rz };
                int rtn = proxy.SetExToolList(id, descEtcp, descEtool);
                if (log != null)
                {
                    log.LogInfo($"SetExToolList({id},{descEtcp[0]},{descEtcp[1]},{descEtcp[2]},{descEtcp[3]},{descEtcp[4]},{descEtcp[5]},{descEtool[0]},{descEtool[1]},{descEtool[2]},{descEtool[3]},{descEtool[4]},{descEtool[5]}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置工件参考点-三点法
         * @param [in] point_num 点编号,范围[1~3] 
         * @return 错误码
         */
        public int SetWObjCoordPoint(int point_num)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetWObjCoordPoint(point_num);
                if (log != null)
                {
                    log.LogInfo($"SetWObjCoordPoint({point_num}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  计算工件坐标系
         * @param [in] method 计算方法 0：原点-x轴-z轴  1：原点-x轴-xy平面
         * @param [in] refFrame 参考坐标系
         * @param [out] wobj_pose 工件坐标系
         * @return 错误码
         */
        public int ComputeWObjCoord(int method, int refFrame, ref DescPose wobj_pose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                object[] result = proxy.ComputeWObjCoord(method, refFrame);
                if ((int)result[0] == 0)
                {
                    wobj_pose.tran.x = (double)result[1];
                    wobj_pose.tran.y = (double)result[2];
                    wobj_pose.tran.z = (double)result[3];
                    wobj_pose.rpy.rx = (double)result[4];
                    wobj_pose.rpy.ry = (double)result[5];
                    wobj_pose.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputeWObjCoord(ref {wobj_pose.tran.x},ref {wobj_pose.tran.y},ref {wobj_pose.tran.z},ref {wobj_pose.rpy.rx},ref {wobj_pose.rpy.ry},ref {wobj_pose.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }


        /**
         * @brief  设置工件坐标系
         * @param  [in] id 坐标系编号，范围[1~15]
         * @param  [in] coord  工件坐标系相对于末端法兰中心位姿
         * @param  [in] refFrame 参考坐标系
         * @return  错误码
         */
        public int SetWObjCoord(int id, DescPose coord, int refFrame)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descCoord = new double[6] { coord.tran.x, coord.tran.y, coord.tran.z, coord.rpy.rx, coord.rpy.ry, coord.rpy.rz };
                int rtn = proxy.SetWObjCoord(id, descCoord, refFrame);
                if (log != null)
                {
                    log.LogInfo($"SetWObjCoord({id},{descCoord[0]},{descCoord[1]},{descCoord[2]},{descCoord[3]},{descCoord[4]},{descCoord[5]}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置工件坐标系列表
         * @param  [in] id 坐标系编号，范围[0~14]
         * @param  [in] coord  工件坐标系相对于末端法兰中心位姿
         * @param  [in] refFrame 参考坐标系
         * @return  错误码
         */
        public int SetWObjList(int id, DescPose coord, int refFrame)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descCoord = new double[6] { coord.tran.x, coord.tran.y, coord.tran.z, coord.rpy.rx, coord.rpy.ry, coord.rpy.rz };
                int rtn = proxy.SetWObjList(id, descCoord, refFrame);
                if (log != null)
                {
                    log.LogInfo($"SetWObjList({id},{descCoord[0]},{descCoord[1]},{descCoord[2]},{descCoord[3]},{descCoord[4]},{descCoord[5]}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  工件坐标系点位转换开始
         * @param  [in] workpieceID 工件号[0-14]
         * @return  错误码，成功返回0
         */
        public int WorkPieceTrsfStart(int workpieceID)
        {
            if (IsSockComError())
                return g_sock_com_err;

            try
            {
                int errcode = proxy.WorkPieceTrsfStart(workpieceID);
                if (errcode != 0)
                {
                    log?.LogError($"execute WorkPieceTrsfStart fail {errcode}");
                    return errcode;
                }
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  工件坐标系点位转换结束
         * @return  错误码，成功返回0
         */
        public int WorkPieceTrsfEnd()
        {
            if (IsSockComError())
                return g_sock_com_err;

            try
            {
                int errcode = proxy.WorkPieceTrsfEnd();
                if (errcode != 0)
                {
                    log?.LogError($"execute WorkPieceTrsfEnd fail {errcode}");
                    return errcode;
                }
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置末端负载重量
         * @param  [in] loadNum 负载编号
         * @param  [in] weight  负载重量，单位kg
         * @return  错误码
         */
        public int SetLoadWeight(int loadNum, float weight)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLoadWeight(loadNum, weight);
                if (log != null)
                {
                    log.LogInfo($"SetLoadWeight({weight}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置末端负载质心坐标
         * @param  [in] coord 质心坐标，单位mm
         * @return  错误码
         */
        public int SetLoadCoord(DescTran coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLoadCoord(coord.x, coord.y, coord.z,0);
                if (log != null)
                {
                    log.LogInfo($"SetLoadCoord({coord.x},{coord.y},{coord.z}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
		 * @brief  设置末端负载质心坐标
		 * @param  [in] loadNum 负载编号
		 * @param  [in] coord 质心坐标，单位mm
		 * @return  错误码
		 */
        public int SetLoadCoord(int loadNum, DescTran coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLoadCoord(coord.x, coord.y, coord.z, loadNum);
                if (log != null)
                {
                    log.LogInfo($"SetLoadCoord({coord.x},{coord.y},{coord.z}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
         * @brief  设置机器人安装方式
         * @param  [in] install  安装方式，0-正装，1-侧装，2-倒装
         * @return  错误码
         */
        public int SetRobotInstallPos(byte install)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetRobotInstallPos(install);
                if (log != null)
                {
                    log.LogInfo($"SetRobotInstallPos({install}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError($"RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置机器人安装角度，自由安装
         * @param  [in] yangle  倾斜角
         * @param  [in] zangle  旋转角
         * @return  错误码
         */
        public int SetRobotInstallAngle(double yangle, double zangle)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetRobotInstallAngle(yangle, zangle);
                if (log != null)
                {
                    log.LogInfo($"SetRobotInstallAngle({yangle},{zangle}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  等待指定时间
         * @param  [in]  t_ms  单位ms
         * @return  错误码
         */
        public int WaitMs(int t_ms)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WaitMs(t_ms);
                if (log != null)
                {
                    log.LogInfo($"WaitMs({t_ms}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置碰撞等级
         * @param  [in]  mode  0-等级，1-百分比
         * @param  [in]  level 碰撞阈值，等级对应范围[],百分比对应范围[0~1]
         * @param  [in]  config 0-不更新配置文件，1-更新配置文件
         * @return  错误码
         */
        public int SetAnticollision(int mode, double[] level, int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] collisionLevel = level;
                if (mode == 1)
                {
                    collisionLevel = Array.ConvertAll<double, double>(level, t => Convert.ToDouble(t) * 10);
                }
                else
                {
                    collisionLevel = level;
                }
                int rtn = proxy.SetAnticollision(mode, collisionLevel, config);
                if (log != null)
                {
                    log.LogInfo($"SetAnticollision({mode},{collisionLevel[0]},{collisionLevel[1]},{collisionLevel[2]},{collisionLevel[3]},{collisionLevel[4]},{collisionLevel[5]},{config}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置碰撞后策略
         * @param  [in] strategy  0-报错停止，1-继续运行
         * @param  [in] safeTime  安全停止时间[1000 - 2000]ms
         * @param  [in] safeDistance  安全停止距离[1-150]mm
         * @param  [in] safeVel  tcp安全停止速度 [50-250]mm/s
         * @param  [in] safetyMargin  j1-j6安全系数[1-10]
         * @return  错误码
         */
        public int SetCollisionStrategy(int strategy, int safeTime, int safeDistance, int safeVel, int[] safetyMargin)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetCollisionStrategy(strategy, safeTime, safeDistance, safeVel, safetyMargin);
                if (log != null)
                {
                    log.LogInfo($"SetCollisionStrategy({strategy}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取安全配置参数校验和
         * @param  [out] status 校验状态，0-有效，1-校验中，2-校验失败
         * @param  [out] checksum 校验和 8位16进制
         * @return  错误码
         */
        public int GetSafetyParamsCheckSum(ref int status, ref uint checksum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetSafetyParamsCheckSum();
                int errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    status = Convert.ToInt32(result[1]);
                    checksum = (uint)(Convert.ToInt64(result[2]) & 0xFFFFFFFF);
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"execute GetSafetyParamsCheckSum fail {errcode}");
                    }
                }

                if (log != null)
                {
                    log.LogInfo($"GetSafetyParamsCheckSum(ref {status},ref 0x{checksum:X8}) : {errcode}");
                }
                return errcode;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  安全操作密码校验
         * @param  [in] status 校验，0-开启，1-关闭
         * @param  [in] password 密码
         * @return  错误码
         */
        public int SafetyOPPasswordCheck(int status, string password)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SafetyOPPasswordCheck(status, password);
                if (log != null)
                {
                    log.LogInfo($"SafetyOPPasswordCheck({status},{password}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置正限位
         * @param  [in] limit 六个关节位置，单位deg
         * @return  错误码
         */
        public int SetLimitPositive(double[] limit)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLimitPositive(limit);
                if (log != null)
                {
                    log.LogInfo($"SetLimitPositive({limit}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置负限位
         * @param  [in] limit 六个关节位置，单位deg
         * @return  错误码
         */
        public int SetLimitNegative(double[] limit)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLimitNegative(limit);
                if (log != null)
                {
                    log.LogInfo($"SetLimitNegative({limit}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  错误状态清除
         * @return  错误码
         */
        public int ResetAllError()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ResetAllError();
                if (log != null)
                {
                    log.LogInfo($"ResetAllError() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  关节摩擦力补偿开关
         * @param  [in]  state  0-关，1-开
         * @return  错误码
         */
        public int FrictionCompensationOnOff(byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FrictionCompensationOnOff(state);
                if (log != null)
                {
                    log.LogInfo($"FrictionCompensationOnOff({state}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置关节摩擦力补偿系数-正装
         * @param  [in]  coeff 六个关节补偿系数，范围[0~1]
         * @return  错误码
         */
        public int SetFrictionValue_level(double[] coeff)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetFrictionValue_level(coeff);
                if (log != null)
                {
                    log.LogInfo($"SetFrictionValue_level({coeff}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置关节摩擦力补偿系数-侧装
         * @param  [in]  coeff 六个关节补偿系数，范围[0~1]
         * @return  错误码
         */
        public int SetFrictionValue_wall(double[] coeff)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetFrictionValue_wall(coeff);
                if (log != null)
                {
                    log.LogInfo($"SetFrictionValue_wall({coeff}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置关节摩擦力补偿系数-倒装
         * @param  [in]  coeff 六个关节补偿系数，范围[0~1]
         * @return  错误码
         */
        public int SetFrictionValue_ceiling(double[] coeff)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetFrictionValue_ceiling(coeff);
                if (log != null)
                {
                    log.LogInfo($"SetFrictionValue_ceiling({coeff}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置关节摩擦力补偿系数-自由安装
         * @param  [in]  coeff 六个关节补偿系数，范围[0~1]
         * @return  错误码
         */
        public int SetFrictionValue_freedom(double[] coeff)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetFrictionValue_freedom(coeff);
                if (log != null)
                {
                    log.LogInfo($"SetFrictionValue_freedom({coeff}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取机器人安装角度
         * @param  [out] yangle 倾斜角
         * @param  [out] zangle 旋转角
         * @return  错误码
         */
        public int GetRobotInstallAngle(ref double yangle, ref double zangle)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetRobotInstallAngle();
                if ((int)result[0] == 0)
                {
                    yangle = (double)result[1];
                    zangle = (double)result[2];
                }
                if (log != null)
                {
                    log.LogInfo($"GetRobotInstallAngle(ref {yangle}, ref {zangle}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (log != null)
                {
                    log.LogError($"RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取系统变量值
         * @param  [in] id 系统变量编号，范围[1~20]
         * @param  [out] value  系统变量值
         * @return  错误码
         */
        public int GetSysVarValue(int id, ref double value)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetSysVarValue(id);
                if ((int)result[0] == 0)
                {
                    value = (double)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetSysVarValue({id}, ref {value}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取当前关节位置(角度)
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] jPos 六个关节位置，单位deg
         * @return  错误码
         */
        public int GetActualJointPosDegree(byte flag, ref JointPos jPos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            //if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            //{
            //    for (int i = 0; i < 6; i++)
            //    {
            //        jPos.jPos[i] = robot_state_pkg.jt_cur_pos[i];
            //    }
            //}
            //else
            //{
            //    errcode = g_sock_com_err;
            //}

            //修改为RPC方法获取
            try
            {
                object[] result = proxy.GetActualJointPosDegree(flag);
                errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetActualJointPosDegree fail: {errcode}.");
                    }
                    return errcode;
                }
                for (int i = 0; i < 6; i++)
                {
                    jPos.jPos[i] = (double)result[i + 1];
                }
            }
            catch (Exception ex)
            {
                if (log != null)
            {
                    log.LogError($"RPC exception in GetActualJointPosDegree: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualJointPosDegree({flag}, ref {jPos.jPos[0]},ref {jPos.jPos[1]},ref {jPos.jPos[2]},ref {jPos.jPos[3]}, ref {jPos.jPos[4]}, ref {jPos.jPos[5]}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取当前关节位置(弧度)
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] jPos 六个关节位置，单位rad
         * @return  错误码
         */
        public int GetActualJointPosRadian(byte flag, ref JointPos jPos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetActualJointPosRadian(flag);
                if ((int)result[0] == 0)
                {
                    jPos.jPos[0] = (double)result[1];
                    jPos.jPos[1] = (double)result[2];
                    jPos.jPos[2] = (double)result[3];
                    jPos.jPos[3] = (double)result[4];
                    jPos.jPos[4] = (double)result[5];
                    jPos.jPos[5] = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetActualJointPosRadian({flag},ref {jPos.jPos[0]},ref {jPos.jPos[1]}, ref {jPos.jPos[2]}, ref {jPos.jPos[3]}, ref {jPos.jPos[4]}, ref {jPos.jPos[5]}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取关节反馈速度-deg/s
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] speed 六个关节速度
         * @return  错误码 
         */
        public int GetActualJointSpeedsDegree(byte flag, ref double[] speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            int i;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                for (i = 0; i < 6; i++)
                {
                    speed[i] = (double)robot_state_pkg.actual_qd[i];
                }
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualJointSpeedsDegree({flag},ref {speed[0]},ref {speed[1]}, ref {speed[2]}, ref {speed[3]}, ref {speed[4]}, ref {speed[5]}) : {errcode}");
            }
            return errcode;
        }


        /**
         * @brief  获取关节反馈加速度-deg/s^2
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] acc 六个关节加速度
         * @return  错误码 
         */
        public int GetActualJointAccDegree(byte flag, ref double[] acc)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            int i;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                for (i = 0; i < 6; i++)
                {
                    acc[i] = robot_state_pkg.actual_qdd[i];
                }
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualJointAccDegree({flag},ref {acc[0]},ref {acc[1]}, ref {acc[2]}, ref {acc[3]}, ref {acc[4]}, ref {acc[5]}) : {errcode}");
            }
            return errcode;

        }

        /**
         * @brief  获取TCP指令速度
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] tcp_speed 线性速度
         * @param  [out] ori_speed 姿态速度
         * @return  错误码 
         */
        public int GetTargetTCPCompositeSpeed(byte flag, ref double tcp_speed, ref double ori_speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                tcp_speed = (double)robot_state_pkg.target_TCP_CmpSpeed[0];
                ori_speed = (double)robot_state_pkg.target_TCP_CmpSpeed[1];
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetTargetTCPCompositeSpeed({flag},ref {tcp_speed},ref {ori_speed}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取TCP反馈速度
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] tcp_speed 线性速度
         * @param  [out] ori_speed 姿态速度
         * @return  错误码 
         */
        public int GetActualTCPCompositeSpeed(byte flag, ref double tcp_speed, ref double ori_speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                tcp_speed = (double)robot_state_pkg.actual_TCP_CmpSpeed[0];
                ori_speed = (double)robot_state_pkg.actual_TCP_CmpSpeed[1];
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualTCPCompositeSpeed({flag},ref {tcp_speed},ref {ori_speed}) : {errcode}");
            }
            return errcode;

        }

        /**
         * @brief  获取TCP指令速度
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] speed [x,y,z,rx,ry,rz]速度
         * @return  错误码 
         */
        public int GetTargetTCPSpeed(byte flag, ref double[] speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            int i;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                for (i = 0; i < 6; i++)
                {
                    speed[i] = (double)robot_state_pkg.target_TCP_Speed[i];
                }
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetTargetTCPSpeed({flag},ref {speed[0]},ref {speed[1]}, ref {speed[2]}, ref {speed[3]}, ref {speed[4]}, ref {speed[5]}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取TCP反馈速度
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] speed [x,y,z,rx,ry,rz]速度
         * @return  错误码 
         */
        public int GetActualTCPSpeed(byte flag, ref double[] speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            int i;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                for (i = 0; i < 6; i++)
                {
                    speed[i] = (double)robot_state_pkg.actual_TCP_Speed[i];
                }
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualTCPSpeed({flag},ref {speed[0]},ref {speed[1]}, ref {speed[2]}, ref {speed[3]}, ref {speed[4]}, ref {speed[5]}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取当前工具位姿
         * @param  [in] flag  0-阻塞，1-非阻塞
         * @param  [out] desc_pos  工具位姿
         * @return  错误码
         */
        public int GetActualTCPPose(byte flag, ref DescPose desc_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            //if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            //{
            //    desc_pos.tran.x = robot_state_pkg.tl_cur_pos[0];
            //    desc_pos.tran.y = robot_state_pkg.tl_cur_pos[1];
            //    desc_pos.tran.z = robot_state_pkg.tl_cur_pos[2];
            //    desc_pos.rpy.rx = robot_state_pkg.tl_cur_pos[3];
            //    desc_pos.rpy.ry = robot_state_pkg.tl_cur_pos[4];
            //    desc_pos.rpy.rz = robot_state_pkg.tl_cur_pos[5];
            //}
            //else
            //{
            //    errcode = g_sock_com_err;
            //}

            //修改为RPC方法获取保证准确
            try
            {
                object[] result = proxy.GetActualTCPPose(flag);
                errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetActualTCPPose fail: {errcode}.");
                    }
                    return errcode;
                }
                desc_pos.tran.x = (double)result[1];
                desc_pos.tran.y = (double)result[2];
                desc_pos.tran.z = (double)result[3];
                desc_pos.rpy.rx = (double)result[4];
                desc_pos.rpy.ry = (double)result[5];
                desc_pos.rpy.rz = (double)result[6];
            }
            catch (Exception ex)
            {
                if (log != null)
            {
                    log.LogError($"RPC exception in GetActualTCPPose: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualTCPPose({flag}, ref {desc_pos.tran.x},ref {desc_pos.tran.y},ref {desc_pos.tran.z},ref {desc_pos.rpy.rx},ref {desc_pos.rpy.ry},ref {desc_pos.rpy.rz},) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取当前工具坐标系编号
         * @param  [in] flag  0-阻塞，1-非阻塞
         * @param  [out] id  工具坐标系编号
         * @return  错误码
         */
        public int GetActualTCPNum(byte flag, ref int id)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                id = robot_state_pkg.tool;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualTCPNum({flag}, ref {id}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取当前工件坐标系编号
         * @param  [in] flag  0-阻塞，1-非阻塞
         * @param  [out] id  工件坐标系编号
         * @return  错误码
         */
        public int GetActualWObjNum(byte flag, ref int id)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                id = robot_state_pkg.user;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualWObjNum({flag}, ref {id}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取当前末端法兰位姿
         * @param  [in] flag  0-阻塞，1-非阻塞
         * @param  [out] desc_pos  法兰位姿
         * @return  错误码
         */
        public int GetActualToolFlangePose(byte flag, ref DescPose desc_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                desc_pos.tran.x = robot_state_pkg.flange_cur_pos[0];
                desc_pos.tran.y = robot_state_pkg.flange_cur_pos[1];
                desc_pos.tran.z = robot_state_pkg.flange_cur_pos[2];
                desc_pos.rpy.rx = robot_state_pkg.flange_cur_pos[3];
                desc_pos.rpy.ry = robot_state_pkg.flange_cur_pos[4];
                desc_pos.rpy.rz = robot_state_pkg.flange_cur_pos[5];
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetActualToolFlangePose({flag}, ref {desc_pos.tran.x},ref {desc_pos.tran.y},ref {desc_pos.tran.z},ref {desc_pos.rpy.rx},ref {desc_pos.rpy.ry},ref {desc_pos.rpy.rz},) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  逆运动学求解
         * @param  [in] type 0-绝对位姿(基坐标系)，1-增量位姿(基坐标系)，2-增量位姿(工具坐标系)
         * @param  [in] desc_pos 笛卡尔位姿
         * @param  [in] config 关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
         * @param  [out] joint_pos 关节位置
         * @return  错误码
         */
        public int GetInverseKin(int type, DescPose desc_pos, int config, ref JointPos joint_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                object[] result = proxy.GetInverseKin(type, descPos, config);
                if ((int)result[0] == 0)
                {
                    joint_pos.jPos[0] = (double)result[1];
                    joint_pos.jPos[1] = (double)result[2];
                    joint_pos.jPos[2] = (double)result[3];
                    joint_pos.jPos[3] = (double)result[4];
                    joint_pos.jPos[4] = (double)result[5];
                    joint_pos.jPos[5] = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetInverseKin({type},{descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]},{config},ref {joint_pos.jPos[0]},ref {joint_pos.jPos[1]}, ref {joint_pos.jPos[2]}, ref {joint_pos.jPos[3]}, ref {joint_pos.jPos[4]}, ref {joint_pos.jPos[5]}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  逆运动学求解，参考指定关节位置求解
         * @param  [in] posMode 0绝对位姿， 1相对位姿-基坐标系   2相对位姿-工具坐标系
         * @param  [in] desc_pos 笛卡尔位姿
         * @param  [in] joint_pos_ref 参考关节位置
         * @param  [out] joint_pos 关节位置
         * @return  错误码
         */
        public int GetInverseKinRef(int posMode, DescPose desc_pos, JointPos joint_pos_ref, ref JointPos joint_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                double[] jointPos = joint_pos_ref.jPos;
                object[] result = proxy.GetInverseKinRef(posMode, descPos, jointPos);
                if ((int)result[0] == 0)
                {
                    joint_pos.jPos[0] = (double)result[1];
                    joint_pos.jPos[1] = (double)result[2];
                    joint_pos.jPos[2] = (double)result[3];
                    joint_pos.jPos[3] = (double)result[4];
                    joint_pos.jPos[4] = (double)result[5];
                    joint_pos.jPos[5] = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetInverseKinRef({posMode},{descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]},{jointPos[0]},{jointPos[1]},{jointPos[2]},{jointPos[3]},{jointPos[4]},{jointPos[5]},ref {joint_pos.jPos[0]},ref {joint_pos.jPos[1]}, ref {joint_pos.jPos[2]}, ref {joint_pos.jPos[3]}, ref {joint_pos.jPos[4]}, ref {joint_pos.jPos[5]}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  逆运动学求解，参考指定关节位置判断是否有解
         * @param  [in] posMode 0绝对位姿， 1相对位姿-基坐标系   2相对位姿-工具坐标系
         * @param  [in] desc_pos 笛卡尔位姿
         * @param  [in] joint_pos_参考关节位置
         * @param  [out] hasResult 0-无解，1-有解
         * @return  错误码
         */
        public int GetInverseKinHasSolution(int posMode, DescPose desc_pos, JointPos joint_pos_ref, ref bool hasResult)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                double[] jointPos = joint_pos_ref.jPos;
                object[] result = proxy.GetInverseKinHasSolution(posMode, descPos, jointPos);
                if ((int)result[0] == 0)
                {
                    hasResult = (bool)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetInverseKinHasSolution({posMode}, {desc_pos.tran.x},{desc_pos.tran.y},{desc_pos.tran.z},{desc_pos.rpy.rx},{desc_pos.rpy.ry},{desc_pos.rpy.rz},{jointPos[0]},{jointPos[1]},{jointPos[2]},{jointPos[3]},{jointPos[4]},{jointPos[5]},{hasResult}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {

                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  正运动学求解
         * @param  [in] joint_pos 关节位置
         * @param  [out] desc_pos 笛卡尔位姿
         * @return  错误码
         */
        public int GetForwardKin(JointPos joint_pos, ref DescPose desc_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] jointPos = joint_pos.jPos;
                object[] result = proxy.GetForwardKin(jointPos);
                if ((int)result[0] == 0)
                {
                    desc_pos.tran.x = (double)result[1];
                    desc_pos.tran.y = (double)result[2];
                    desc_pos.tran.z = (double)result[3];
                    desc_pos.rpy.rx = (double)result[4];
                    desc_pos.rpy.ry = (double)result[5];
                    desc_pos.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetForwardKin({jointPos[0]},{jointPos[1]},{jointPos[2]},{jointPos[3]},{jointPos[4]},{jointPos[5]}, ref {desc_pos.tran.x},ref {desc_pos.tran.y},ref {desc_pos.tran.z},ref {desc_pos.rpy.rx},ref {desc_pos.rpy.ry},ref {desc_pos.rpy.rz},) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 获取当前关节转矩
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] torques 关节转矩
         * @return  错误码
         */
        public int GetJointTorques(byte flag, double[] torques)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            } 
            int errcode = 0;
            int i;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                for (i = 0; i < 6; i++)
                {
                    torques[i] = (float)robot_state_pkg.jt_cur_tor[i];
                }
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetJointTorques({flag}, {torques[0]},{torques[1]},{torques[2]},{torques[3]},{torques[4]},{torques[5]},{torques}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取当前负载的重量
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] weight 负载重量，单位kg
         * @return  错误码
         */
        public int GetTargetPayload(byte flag, ref double weight)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetTargetPayload(flag);
                if ((int)result[0] == 0)
                {
                    weight = (double)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetTargetPayload({flag}, {weight}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取当前负载的质心
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] cog 负载质心，单位mm
         * @return  错误码
         */
        public int GetTargetPayloadCog(byte flag, ref DescTran cog)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetTargetPayloadCog(flag);
                if ((int)result[0] == 0)
                {
                    cog.x = (double)result[1];
                    cog.y = (double)result[2];
                    cog.z = (double)result[3];
                }
                if (log != null)
                {
                    log.LogInfo($"GetTargetPayloadCog({flag},ref {cog.x},ref {cog.y},ref {cog.z}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取当前工具坐标系
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] desc_pos 工具坐标系位姿
         * @return  错误码
         */
        public int GetTCPOffset(byte flag, ref DescPose desc_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetTCPOffset(flag);
                if ((int)result[0] == 0)
                {
                    desc_pos.tran.x = (double)result[1];
                    desc_pos.tran.y = (double)result[2];
                    desc_pos.tran.z = (double)result[3];
                    desc_pos.rpy.rx = (double)result[4];
                    desc_pos.rpy.ry = (double)result[5];
                    desc_pos.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetTCPOffset({flag},ref {desc_pos.tran.x},ref {desc_pos.tran.y},ref {desc_pos.tran.z},ref {desc_pos.rpy.rx},ref {desc_pos.rpy.ry},ref {desc_pos.rpy.rz},) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取当前工件坐标系
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] desc_pos 工件坐标系位姿
         * @return  错误码
         */
        public int GetWObjOffset(byte flag, ref DescPose desc_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetWObjOffset(flag);
                if ((int)result[0] == 0)
                {
                    desc_pos.tran.x = (double)result[1];
                    desc_pos.tran.y = (double)result[2];
                    desc_pos.tran.z = (double)result[3];
                    desc_pos.rpy.rx = (double)result[4];
                    desc_pos.rpy.ry = (double)result[5];
                    desc_pos.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetWObjOffset({flag},ref {desc_pos.tran.x},ref {desc_pos.tran.y},ref {desc_pos.tran.z},ref {desc_pos.rpy.rx},ref {desc_pos.rpy.ry},ref {desc_pos.rpy.rz},) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取关节软限位角度
         * @param  [in] flag 0-阻塞，1-非阻塞	 
         * @param  [out] negative  负限位角度，单位deg
         * @param  [out] positive  正限位角度，单位deg
         * @return  错误码
         */
        public int GetJointSoftLimitDeg(byte flag, ref double[] negative, ref double[] positive)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetJointSoftLimitDeg(flag);
                if ((int)result[0] == 0)
                {
                    negative[0] = (double)result[1];
                    positive[0] = (double)result[2];
                    negative[1] = (double)result[3];
                    positive[1] = (double)result[4];
                    negative[2] = (double)result[5];
                    positive[2] = (double)result[6];
                    negative[3] = (double)result[7];
                    positive[3] = (double)result[8];
                    negative[4] = (double)result[9];
                    positive[4] = (double)result[10];
                    negative[5] = (double)result[11];
                    positive[5] = (double)result[12];
                }
                if (log != null)
                {
                    log.LogInfo($"GetJointSoftLimitDeg({flag},{negative[0]},{negative[1]},{negative[2]},{negative[3]},{negative[4]},{negative[5]},{positive[0]},{positive[1]},{positive[2]},{positive[3]},{positive[4]},{positive[5]})");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
        * @brief  获取系统时间
        * @param  [out] t_ms 单位ms,可按照UTC时间转换,机器人故障状态下获取CLock为0并返回错误码
        * @return  错误码
        */
        public int GetSystemClock(ref double t_ms)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetSystemClock();
                if ((int)result[0] == 0)
                {
                    t_ms = (double)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetSystemClock(ref {t_ms}) : {(int)result[0]}");
                }
                int errcode = (int)result[0];
                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取机器人当前关节配置
         * @param  [out]  config  关节空间配置，范围[0~7]
         * @return  错误码
         */
        public int GetRobotCurJointsConfig(ref int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetRobotCurJointsConfig();
                if ((int)result[0] == 0)
                {
                    config = (int)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetRobotCurJointsConfig(ref {config}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取机器人默认速度
         * @param  [out]  vel  速度，单位mm/s
         * @return  错误码
         */
        public int GetDefaultTransVel(ref double vel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetDefaultTransVel();
                if ((int)result[0] == 0)
                {
                    vel = (double)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetDefaultTransVel(ref {vel}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  查询机器人运动是否完成
         * @param  [out]  state  0-未完成，1-完成
         * @return  错误码
         */
        public int GetRobotMotionDone(ref byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                state = (byte)robot_state_pkg.motion_done;
            }
            else
            {
                errcode = g_sock_com_err;
            }

            if (log != null)
            {
                //log.LogInfo($"GetRobotMotionDone(ref {state}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief  查询机器人错误码
         * @param  [out]  maincode  主错误码
         * @param  [out]  subcode   子错误码
         * @return  错误码
         */
        public int GetRobotErrorCode(ref int maincode, ref int subcode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                maincode = robot_state_pkg.main_code;
                subcode = robot_state_pkg.sub_code;
            }
            else
            {
                errcode = g_sock_com_err;
            }

            if (log != null)
            {
                log.LogInfo($"GetRobotErrorCode(ref {maincode}, ref {subcode}) : {errcode}");
            }

            return errcode;
        }

        private int GetError()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int err = 0;
            int ree = 0;
            object[] result = proxy.GetRobotErrorCode();
            if ((int)result[0] == 0)
            {
                err = (int)result[1];
                ree = (int)result[2];
            }
            if (log != null)
            {
                log.LogInfo($"GetError( {err}, {ree}");
            }
            return (int)result[0];
        }

        /**
         * @brief  查询机器人示教管理点位数据
         * @param  [in]   name  点位名
         * @param  [out]  data   点位数据double[20]{x,y,z,rx,ry,rz,j1,j2,j3,j4,j5,j6,tool,wobj,speed,acc,e1,e2,e3,e4}
         * @return  错误码
         */
        public int GetRobotTeachingPoint(string name, ref double[] data)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetRobotTeachingPoint(name);
                Console.WriteLine("data is: {0} \n", result[0]);
                if ((int)result[0] == 0)
                {
                    string paramStr = (string)result[1];
                    //Console.WriteLine("data is: {0} \n", (string)result[1]);
                    string[] parS = paramStr.Split(',');
                    if (parS.Length != 20)
                    {
                        log.LogError("get Teaching Point size fail");
                        return -1;
                    }
                    for (int i = 0; i < 20; i++)
                    {
                        data[i] = double.Parse(parS[i]);
                    }
                    return (int)result[0];
                }
                if (log != null)
                {
                    log.LogInfo($"GetRobotTeachingPoint(ref {name},ref {data[0]},ref {data[1]},ref {data[2]},ref {data[3]},ref {data[4]},ref {data[5]},ref {data[6]},ref {data[7]},ref {data[8]},ref {data[9]},ref {data[10]},ref {data[11]},ref {data[12]},ref {data[13]},ref {data[14]},ref {data[15]},ref {data[16]},ref {data[17]},ref {data[18]},ref {data[19]}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (log != null)
                {
                    log.LogError($"RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief  查询机器人运动队列缓存长度
         * @param  [out]  len  缓存长度
         * @return  错误码
         */
        public int GetMotionQueueLength(ref int len)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                len = robot_state_pkg.mc_queue_len;
            }
            else
            {
                errcode = g_sock_com_err;
            }

            if (log != null)
            {
                log.LogInfo($"GetMotionQueueLength(ref {len}) : {errcode}");
            }

            return errcode;
        }


        /**
         * @brief  设置TPD轨迹记录参数
         * @param  [in] type  记录数据类型，1-关节位置
         * @param  [in] name  轨迹文件名
         * @param  [in] period_ms  数据采样周期，固定值2ms或4ms或8ms
         * @param  [in] di_choose  DI选择,bit0~bit7对应控制箱DI0~DI7，bit8~bit9对应末端DI0~DI1，0-不选择，1-选择
         * @param  [in] do_choose  DO选择,bit0~bit7对应控制箱DO0~DO7，bit8~bit9对应末端DO0~DO1，0-不选择，1-选择
         * @return  错误码
         */
        public int SetTPDParam(int type, string name, int period_ms, UInt16 di_choose, UInt16 do_choose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTPDParam(type, name, period_ms, di_choose, do_choose);
                if (log != null)
                {
                    log.LogInfo($"SetTPDParam({type},{name},{period_ms},{di_choose},{do_choose}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  开始TPD轨迹记录
         * @param  [in] type  记录数据类型，1-关节位置
         * @param  [in] name  轨迹文件名
         * @param  [in] period_ms  数据采样周期，固定值2ms或4ms或8ms
         * @param  [in] di_choose  DI选择,bit0~bit7对应控制箱DI0~DI7，bit8~bit9对应末端DI0~DI1，0-不选择，1-选择
         * @param  [in] do_choose  DO选择,bit0~bit7对应控制箱DO0~DO7，bit8~bit9对应末端DO0~DO1，0-不选择，1-选择
         * @return  错误码
         */
        public int SetTPDStart(int type, string name, int period_ms, UInt16 di_choose, UInt16 do_choose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTPDStart(type, name, period_ms, di_choose, do_choose);
                if (log != null)
                {
                    log.LogInfo($"SetTPDStart({type},{name},{period_ms},{di_choose},{do_choose}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  停止TPD轨迹记录
         * @return  错误码
         */
        public int SetWebTPDStop()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetWebTPDStop();
                if (log != null)
                {
                    log.LogInfo($"SetWebTPDStop() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  删除TPD轨迹记录
         * @param  [in] name  轨迹文件名
         * @return  错误码
         */
        public int SetTPDDelete(string name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTPDDelete(name);
                if (log != null)
                {
                    log.LogInfo($"SetTPDDelete({name}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  TPD轨迹预加载
         * @param  [in] name  轨迹文件名
         * @return  错误码
         */
        public int LoadTPD(string name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LoadTPD(name);
                if (log != null)
                {
                    log.LogInfo($"LoadTPD({name}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取TPD轨迹起始位姿
         * @param  [in] name 轨迹文件名,不需要文件后缀
         * @return  错误码
         */
        public int GetTPDStartPose(string name, ref DescPose desc_pose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetTPDStartPose(name);
                if ((int)result[0] == 0)
                {
                    desc_pose.tran.x = (double)result[1];
                    desc_pose.tran.y = (double)result[2];
                    desc_pose.tran.z = (double)result[3];
                    desc_pose.rpy.rx = (double)result[4];
                    desc_pose.rpy.ry = (double)result[5];
                    desc_pose.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetTrajectoryStartPose(ref {desc_pose.tran.x},ref {desc_pose.tran.y},ref {desc_pose.tran.z},ref {desc_pose.rpy.rx},ref {desc_pose.rpy.ry},ref {desc_pose.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  TPD轨迹复现
         * @param  [in] name  轨迹文件名
         * @param  [in] blend 0-不平滑，1-平滑
         * @param  [in] ovl  速度缩放百分比，范围[0~100]
         * @return  错误码
         */
        public int MoveTPD(string name, byte blend, float ovl)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.MoveTPD(name, blend, ovl);
                if (log != null)
                {
                    log.LogInfo($"MoveTPD({name}, {blend},{ovl}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  轨迹预处理
         * @param  [in] name  轨迹文件名
         * @param  [in] ovl 速度缩放百分比，范围[0~100]
         * @param  [in] opt 1-控制点，默认为1
         * @return  错误码
         */
        public int LoadTrajectoryJ(string name, float ovl, int opt)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LoadTrajectoryJ(name, ovl, opt);
                if (log != null)
                {
                    log.LogInfo($"LoadTrajectoryJ({name}, {ovl},{opt}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  轨迹复现
         * @return  错误码
         */
        public int MoveTrajectoryJ()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.MoveTrajectoryJ();
                if (log != null)
                {
                    log.LogInfo($"MoveTrajectoryJ() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取轨迹起始位姿
         * @param  [in] name 轨迹文件名
         * @return  错误码
         */
        public int GetTrajectoryStartPose(string name, ref DescPose desc_pose)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetTrajectoryStartPose(name);
                if ((int)result[0] == 0)
                {
                    desc_pose.tran.x = (double)result[1];
                    desc_pose.tran.y = (double)result[2];
                    desc_pose.tran.z = (double)result[3];
                    desc_pose.rpy.rx = (double)result[4];
                    desc_pose.rpy.ry = (double)result[5];
                    desc_pose.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetTrajectoryStartPose(ref {desc_pose.tran.x},ref {desc_pose.tran.y},ref {desc_pose.tran.z},ref {desc_pose.rpy.rx},ref {desc_pose.rpy.ry},ref {desc_pose.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取轨迹点编号
         * @return  错误码
         */
        public int GetTrajectoryPointNum(ref int pnum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int errcode = 0;

                if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
                {
                    pnum = robot_state_pkg.trajectory_pnum;
                }
                else
                {
                    errcode = g_sock_com_err;
                }

                if (log != null)
                {
                    log.LogInfo($"GetTrajectoryPointNum(ref {pnum}) : {errcode}");
                }

                return errcode;
            }
            catch
            {

                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置轨迹运行中的速度
         * @param  [in] ovl 速度百分比
         * @param  [in] mode 0-降速模式 1-直接切换
         * @return  错误码
         */
        public int SetTrajectoryJSpeed(double ovl, int mode = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTrajectoryJSpeed(ovl, mode);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJSpeed({ovl}) {mode}: {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置轨迹运行中的力和扭矩
         * @param  [in] ft 三个方向的力和扭矩，单位N和Nm
         * @return  错误码
         */
        public int SetTrajectoryJForceTorque(ForceTorque ft)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] ftData = new double[6] { ft.fx, ft.fy, ft.fz, ft.tx, ft.ty, ft.tz };
                int rtn = proxy.SetTrajectoryJForceTorque(ftData);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJForceTorque({ftData[0]},{ftData[1]},{ftData[2]},{ftData[3]},{ftData[4]},{ftData[5]}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置轨迹运行中的沿x方向的力
         * @param  [in] fx 沿x方向的力，单位N
         * @return  错误码
         */
        public int SetTrajectoryJForceFx(double fx)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTrajectoryJForceFx(fx);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJForceFx({fx}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置轨迹运行中的沿y方向的力
         * @param  [in] fy 沿y方向的力，单位N
         * @return  错误码
         */
        public int SetTrajectoryJForceFy(double fy)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTrajectoryJForceFy(fy);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJForceFy({fy}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置轨迹运行中的沿z方向的力
         * @param  [in] fz 沿x方向的力，单位N
         * @return  错误码
         */
        public int SetTrajectoryJForceFz(double fz)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTrajectoryJForceFz(fz);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJForceFz({fz}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置轨迹运行中的绕x轴的扭矩
         * @param  [in] tx 绕x轴的扭矩，单位Nm
         * @return  错误码
         */
        public int SetTrajectoryJTorqueTx(double tx)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTrajectoryJTorqueTx(tx);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJTorqueTx({tx}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置轨迹运行中的绕x轴的扭矩
         * @param  [in] ty 绕y轴的扭矩，单位Nm
         * @return  错误码
         */
        public int SetTrajectoryJTorqueTy(double ty)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTrajectoryJTorqueTy(ty);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJTorqueTy({ty}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置轨迹运行中的绕x轴的扭矩
         * @param  [in] tz 绕z轴的扭矩，单位Nm
         * @return  错误码
         */
        public int SetTrajectoryJTorqueTz(double tz)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTrajectoryJTorqueTz(tz);
                if (log != null)
                {
                    log.LogInfo($"SetTrajectoryJTorqueTz({tz}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置开机自动加载默认的作业程序
         * @param  [in] flag  0-开机不自动加载默认程序，1-开机自动加载默认程序
         * @param  [in] program_name 作业程序名及路径，如"/fruser/movej.lua"，其中"/fruser/"为固定路径
         * @return  错误码
         */
        public int LoadDefaultProgConfig(byte flag, string program_name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LoadDefaultProgConfig(flag, program_name);
                if (log != null)
                {
                    log.LogInfo($"LoadDefaultProgConfig({flag},{program_name}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  加载指定的作业程序
         * @param  [in] program_name 作业程序名及路径，如"/fruser/movej.lua"，其中"/fruser/"为固定路径
         * @return  错误码
         */
        public int ProgramLoad(string program_name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ProgramLoad(program_name);
                if (log != null)
                {
                    log.LogInfo($"ProgramLoad({program_name}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取已加载的作业程序名
         * @param  [out] program_name 作业程序名及路径，如"/fruser/movej.lua"，其中"/fruser/"为固定路径
         * @return  错误码
         */
        public int GetLoadedProgram(ref string program_name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetLoadedProgram();
                if ((int)result[0] == 0)
                {
                    program_name = (string)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetLoadedProgram({program_name}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取当前机器人作业程序执行的行号
         * @param  [out] line  行号
         * @return  错误码
         */
        public int GetCurrentLine(ref int line)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetCurrentLine();
                if ((int)result[0] == 0)
                {
                    line = (int)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetCurrentLine({line}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }


        }

        /**
         * @brief  运行当前加载的作业程序
         * @return  错误码
         */
        public int ProgramRun()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.ProgramRun();
                if (log != null)
                {
                    log.LogInfo($"ProgramRun() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  暂停当前运行的作业程序
         * @return  错误码
         */
        public int ProgramPause()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.ProgramPause();
                if (log != null)
                {
                    log.LogInfo($"ProgramPause() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  恢复当前暂停的作业程序
         * @return  错误码
         */
        public int ProgramResume()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.ProgramResume();
                if (log != null)
                {
                    log.LogInfo($"ProgramResume() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  终止当前运行的作业程序
         * @return  错误码
         */
        public int ProgramStop()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ProgramStop();
                if (log != null)
                {
                    log.LogInfo($"ProgramStop() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取机器人作业程序执行状态
         * @param  [out]  state 1-程序停止或无程序运行，2-程序运行中，3-程序暂停
         * @return  错误码
         */
        public int GetProgramState(ref byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                state = robot_state_pkg.robot_state;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetProgramState(ref {state}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  配置夹爪
         * @param  [in] company  夹爪厂商，1-Robotiq，2-慧灵，3-天机，4-大寰，5-知行
         * @param  [in] device  设备号，Robotiq(0-2F-85系列)，慧灵(0-NK系列,1-Z-EFG-100)，天机(0-TEG-110)，大寰(0-PGI-140)，知行(0-CTPM2F20)
         * @param  [in] softvesion  软件版本号，暂不使用，默认为0
         * @param  [in] bus 设备挂在末端总线位置，暂不使用，默认为0
         * @return  错误码
         */
        public int SetGripperConfig(int company, int device, int softvesion, int bus)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetGripperConfig(company, device, softvesion, bus);
                if (log != null)
                {
                    log.LogInfo($"SetGripperConfig({company},{device},{softvesion},{bus}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         *@brief  获取夹爪配置
         *@param  [out] deviceID 夹爪编号
         *@param  [out] company  夹爪厂商，1-Robotiq，2-慧灵，3-天机，4-大寰，5-知行
         *@param  [out] device  设备号，Robotiq(0-2F-85系列)，慧灵(0-NK系列,1-Z-EFG-100)，天机(0-TEG-110)，大寰(0-PGI-140)，知行(0-CTPM2F20)
         *@param  [out] softvesion  软件版本号，暂不使用，默认为0
         *@return  错误码
         */
        public int GetGripperConfig(ref int deviceID, ref int company, ref int device, ref int softvesion)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetGripperConfig();
                if ((int)result[0] == 0)
                {
                    deviceID = (int)result[1] + 1;//目前不支持多夹爪，设置获取值为1
                    company = (int)result[2] + 1;
                    device = (int)result[3];
                    softvesion = (int)result[4];
                }
                if (log != null)
                {
                    log.LogInfo($"GetGripperConfig(ref {deviceID},ref {company},ref {device},ref {softvesion}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  激活夹爪
         * @param  [in] index  夹爪编号
         * @param  [in] act  0-复位，1-激活
         * @return  错误码
         */
        public int ActGripper(int index, byte act)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ActGripper(index, act);
                if (log != null)
                {
                    log.LogInfo($"ActGripper({index},{act}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  控制夹爪
         * @param  [in] index  夹爪编号
         * @param  [in] pos  位置百分比，范围[0~100]
         * @param  [in] vel  速度百分比，范围[0~100]
         * @param  [in] force  力矩百分比，范围[0~100]
         * @param  [in] max_time  最大等待时间，范围[0~30000]，单位ms
         * @param  [in] block  0-阻塞，1-非阻塞
         * @param  [in] type 夹爪类型，0-平行夹爪；1-旋转夹爪
         * @param  [in] rotNum 旋转圈数
         * @param  [in] rotVel 旋转速度百分比[0-100]
         * @param  [in] rotTorque 旋转力矩百分比[0-100]
         * @return  错误码
         */
        public int MoveGripper(int index, int pos, int vel, int force, int max_time, byte block, int type, double rotNum, int rotVel, int rotTorque)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.MoveGripper(index, pos, vel, force, max_time, block, type, rotNum, rotVel, rotTorque);
                if (log != null)
                {
                    log.LogInfo($"MoveGripper({index},{pos},{vel},{force},{max_time},{block}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取夹爪运动状态（401版本起，末端协议与已适配设备夹爪运动状态反馈定义统一）
         * @param  [out] fault  0-无错误，其他-有错误
         * @param  [out] staus  0-运动未完成，1-运动完成未检测到物体 2-运动完成检测到物体 3-运动完成检测到物体掉落
         * @return  错误码
         */
        public int GetGripperMotionDone(ref int fault, ref int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetGripperMotionDone();
                if ((int)result[0] == 0)
                {
                    fault = (int)result[1];
                    status = (int)result[2];
                }
                if (log != null)
                {
                    log.LogInfo($"GetGripperMotionDone(ref {fault},ref {status}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  等待夹爪运动状态（401版本起，末端协议与已适配设备夹爪运动状态反馈定义统一）
         * @param  [in]  staus  0-运动未完成，1-运动完成未检测到物体 2-运动完成检测到物体 3-运动完成检测到物体掉落
         * @param  [in] timeout 超时时间（ms） -1永久等待
         * @param  [in] strategy  0-停止报错，1-继续运行
         * @param  [in] type  0-平行夹爪，1-旋转夹爪
         * @return  错误码
         */
        public int GripperWaitMotionDone(int staus, int timeout, int strategy, int type)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.GripperWaitMotionDone(staus, timeout, strategy, type);
                if (log != null)
                {
                    log.LogInfo($"GripperWaitMotionDone({staus},{timeout},{strategy},{type}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取夹爪激活状态
         * @param  [out] fault  0-无错误，1-有错误
         * @param  [out] status  bit0~bit15对应夹爪编号0~15，bit=0为未激活，bit=1为激活
         * @return  错误码
         */
        public int GetGripperActivateStatus(ref int fault, ref int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                status = robot_state_pkg.gripper_active;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetGripperActivateStatus(ref {fault},ref {status}) : {errcode}");
            }


            return errcode;
        }

        /**
         * @brief  获取夹爪位置
         * @param  [out] fault  0-无错误，1-有错误
         * @param  [out] position  位置百分比，范围0~100%
         * @return  错误码
         */
        public int GetGripperCurPosition(ref int fault, ref int position)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                position = robot_state_pkg.gripper_position;
            }
            else
            {
                errcode = g_sock_com_err;
            }

            if (log != null)
            {
                log.LogInfo($"GetGripperCurPosition(ref {fault},ref {position}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief  获取夹爪速度
         * @param  [out] fault  0-无错误，1-有错误
         * @param  [out] speed  速度百分比，范围0~100%
         * @return  错误码
         */
        public int GetGripperCurSpeed(ref int fault, ref int speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                speed = robot_state_pkg.gripper_speed;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetGripperCurSpeed(ref {fault},ref {speed}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  获取夹爪电流
         * @param  [out] fault  0-无错误，1-有错误
         * @param  [out] current  电流百分比，范围0~100%
         * @return  错误码
         */
        public int GetGripperCurCurrent(ref int fault, ref int current)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                current = robot_state_pkg.gripper_current;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetGripperCurCurrent(ref {fault},ref {current}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief  获取夹爪电压
         * @param  [out] fault  0-无错误，1-有错误
         * @param  [out] voltage  电压,单位0.1V
         * @return  错误码
         */
        public int GetGripperVoltage(ref int fault, ref int voltage)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                voltage = robot_state_pkg.gripper_voltage;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetGripperVoltage(ref {fault},ref {voltage}) : {errcode}");
            }


            return errcode;
        }

        /**
         * @brief  获取夹爪温度
         * @param  [out] fault  0-无错误，1-有错误
         * @param  [out] temp  温度，单位℃
         * @return  错误码
         */
        public int GetGripperTemp(ref int fault, ref int temp)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                temp = robot_state_pkg.gripper_temp;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetGripperTemp(ref {fault},ref {temp}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief  计算预抓取点-视觉
         * @param  [in] desc_pos  抓取点笛卡尔位姿
         * @param  [in] zlength   z轴偏移量
         * @param  [in] zangle    绕z轴旋转偏移量
         * @param  [out] pre_pos  获取点
         * @return  错误码 
         */
        public int ComputePrePick(DescPose desc_pos, double zlength, double zangle, ref DescPose pre_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                object[] result = proxy.ComputePrePick(descPos, zlength, zangle);
                if ((int)result[0] == 0)
                {
                    pre_pos.tran.x = (double)result[1];
                    pre_pos.tran.y = (double)result[2];
                    pre_pos.tran.z = (double)result[3];
                    pre_pos.rpy.rx = (double)result[4];
                    pre_pos.rpy.ry = (double)result[5];
                    pre_pos.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputePrePick({descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]},{zlength},{zangle}, ref {pre_pos.tran.x},ref {pre_pos.tran.y},ref {pre_pos.tran.z},ref {pre_pos.rpy.rx},ref {pre_pos.rpy.ry},ref {pre_pos.rpy.rz},) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  计算撤退点-视觉
         * @param  [in] desc_pos  抓取点笛卡尔位姿
         * @param  [in] zlength   z轴偏移量
         * @param  [in] zangle    绕z轴旋转偏移量
         * @param  [out] post_pos 撤退点
         * @return  错误码 
         */
        public int ComputePostPick(DescPose desc_pos, double zlength, double zangle, ref DescPose post_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                double[] descPos = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                object[] result = proxy.ComputePostPick(descPos, zlength, zangle);
                if ((int)result[0] == 0)
                {
                    post_pos.tran.x = (double)result[1];
                    post_pos.tran.y = (double)result[2];
                    post_pos.tran.z = (double)result[3];
                    post_pos.rpy.rx = (double)result[4];
                    post_pos.rpy.ry = (double)result[5];
                    post_pos.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputePostPick({descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]},{zlength},{zangle}, ref {post_pos.tran.x},ref {post_pos.tran.y},ref {post_pos.tran.z},ref {post_pos.rpy.rx},ref {post_pos.rpy.ry},ref {post_pos.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief  配置力传感器
        * @param  [in] company  力传感器厂商，17-坤维科技，19-航天十一院，20-ATI传感器，21-中科米点，22-伟航敏芯，23-NBIT，24-鑫精诚(XJC)，26-NSR
        * @param  [in] device  设备号，坤维(0-KWR75B)，航天十一院(0-MCS6A-200-4)，ATI(0-AXIA80-M8)，中科米点(0-MST2010)，伟航敏芯(0-WHC6L-YB-10A)，NBIT(0-XLH93003ACS)，鑫精诚XJC(0-XJC-6F-D82)，NSR(0-NSR-FTSensorA)
        * @param  [in] softvesion  软件版本号，暂不使用，默认为0
        * @param  [in] bus 设备挂在末端总线位置，暂不使用，默认为0
        * @return  错误码
        */
        public int FT_SetConfig(int company, int device, int softvesion, int bus)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FT_SetConfig(company, device, softvesion, bus);
                if (log != null)
                {
                    log.LogInfo($"FT_SetConfig({company},{device},{softvesion},{bus}) : {rtn}");
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取力传感器配置
         * @param  [out] deviceID 力传感器编号
         * @param  [out] company  力传感器厂商，待定
         * @param  [out] device  设备号，暂不使用，默认为0
         * @param  [out] softvesion  软件版本号，暂不使用，默认为0
         * 
         * @return  错误码
         */
        public int FT_GetConfig(ref int deviceID, ref int company, ref int device, ref int softvesion)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.FT_GetConfig();
                if ((int)result[0] == 0)
                {
                    deviceID = (int)result[1] + 1;//目前不支持多力传感器，正常设置的都是1
                    company = (int)result[2] + 1;
                    device = (int)result[3];
                    softvesion = (int)result[4];
                }
                if (log != null)
                {
                    log.LogInfo($"FT_GetConfig(ref {deviceID},ref {company},ref {device},ref {softvesion}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  力传感器激活
         * @param  [in] act  0-复位，1-激活
         * @return  错误码
         */
        public int FT_Activate(byte act)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FT_Activate(act);
                if (log != null)
                {
                    log.LogInfo($"FT_Activate({act}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  力传感器校零
         * @param  [in] act  0-去除零点，1-零点矫正
         * @return  错误码
         */
        public int FT_SetZero(byte act)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FT_SetZero(act);
                if (log != null)
                {
                    log.LogInfo($"FT_SetZero({act}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  设置力传感器参考坐标系
         * @param  [in]type  0-工具坐标系，1-基坐标系, 
         * @return  错误码
         */
        public int FT_SetRCS(byte type, DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] coords = new double[6] { coord.tran.x, coord.tran.y, coord.tran.z, coord.rpy.rx, coord.rpy.ry, coord.rpy.rz };
                int rtn = proxy.FT_SetRCS(type, coords);
                if (log != null)
                {
                    log.LogInfo($"FT_SetRCS({type},{coord.tran.x},{coord.tran.y},{coord.tran.z},{coord.rpy.rx},{coord.rpy.ry},{coord.rpy.rz}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief  负载重量辨识记录
         * @param  [in] id  传感器坐标系编号，范围[1~14]
         * @return  错误码
         */
        public int FT_PdIdenRecord(int id)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FT_PdIdenRecord(id);
                if (log != null)
                {
                    log.LogInfo($"FT_PdIdenRecord({id}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  负载重量辨识计算
         * @param  [out] weight  负载重量，单位kg
         * @return  错误码
         */
        public int FT_PdIdenCompute(ref double weight)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.FT_PdIdenCompute();
                if ((int)result[0] == 0)
                {
                    weight = (double)result[1];
                }

                if (log != null)
                {
                    log.LogInfo($"FT_PdIdenCompute(ref {weight}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  负载质心辨识记录
         * @param  [in] id  传感器坐标系编号，范围[1~14]
         * @param  [in] index 点编号，范围[1~3]
         * @return  错误码
         */
        public int FT_PdCogIdenRecord(int id, int index)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FT_PdCogIdenRecord(id, index);
                if (log != null)
                {
                    log.LogInfo($"FT_PdCogIdenRecord({id},{index}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  负载质心辨识计算
         * @param  [out] cog  负载质心，单位mm
         * @return  错误码
         */
        public int FT_PdCogIdenCompute(ref DescTran cog)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.FT_PdCogIdenCompute();
                if ((int)result[0] == 0)
                {
                    cog.x = (double)result[1];
                    cog.y = (double)result[2];
                    cog.z = (double)result[3];
                }
                if (log != null)
                {
                    log.LogInfo($"FT_PdCogIdenCompute(ref {cog.x},ref {cog.y},ref {cog.z}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  获取参考坐标系下力/扭矩数据
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] ft  力/扭矩，fx,fy,fz,tx,ty,tz
         * @return  错误码
         */
        public int FT_GetForceTorqueRCS(byte flag, ref ForceTorque ft)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                ft.fx = robot_state_pkg.ft_sensor_data[0];
                ft.fy = robot_state_pkg.ft_sensor_data[1];
                ft.fz = robot_state_pkg.ft_sensor_data[2];
                ft.tx = robot_state_pkg.ft_sensor_data[3];
                ft.ty = robot_state_pkg.ft_sensor_data[4];
                ft.tz = robot_state_pkg.ft_sensor_data[5];
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"FT_GetForceTorqueRCS({flag},ref {ft.fx},ref {ft.fy},ref {ft.fz},ref {ft.tx},ref {ft.ty},ref {ft.tz}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief  获取力传感器原始力/扭矩数据
         * @param  [in] flag 0-阻塞，1-非阻塞
         * @param  [out] ft  力/扭矩，fx,fy,fz,tx,ty,tz
         * @return  错误码
         */
        public int FT_GetForceTorqueOrigin(byte flag, ref ForceTorque ft)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                ft.fx = robot_state_pkg.ft_sensor_raw_data[0];
                ft.fy = robot_state_pkg.ft_sensor_raw_data[1];
                ft.fz = robot_state_pkg.ft_sensor_raw_data[2];
                ft.tx = robot_state_pkg.ft_sensor_raw_data[3];
                ft.ty = robot_state_pkg.ft_sensor_raw_data[4];
                ft.tz = robot_state_pkg.ft_sensor_raw_data[5];
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"FT_GetForceTorqueOrigin({flag},ref {ft.fx},ref {ft.fy},ref {ft.fz},ref {ft.tx},ref {ft.ty},ref {ft.tz}) : {errcode}");
            }

            return errcode;
        }

        /**
         * @brief  碰撞守护
         * @param  [in] flag 0-关闭碰撞守护，1-开启碰撞守护
         * @param  [in] sensor_id 力传感器编号
         * @param  [in] select  选择六个自由度是否检测碰撞，0-不检测，1-检测
         * @param  [in] ft  碰撞力/扭矩，fx,fy,fz,tx,ty,tz
         * @param  [in] max_threshold 最大阈值
         * @param  [in] min_threshold 最小阈值
         * @note   力/扭矩检测范围：(ft-min_threshold, ft+max_threshold)
         * @return  错误码
         */
        public int FT_Guard(int flag, int sensor_id, int[] select, ForceTorque ft, double[] max_threshold, double[] min_threshold)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] ftData = new double[6] { ft.fx, ft.fy, ft.fz, ft.tx, ft.ty, ft.tz };
                int rtn = proxy.FT_Guard(flag, sensor_id, select, ftData, max_threshold, min_threshold);
                if (log != null)
                {
                    log.LogInfo($"FT_Guard({flag},{sensor_id},{flag},{select[0]},{select[1]},{select[2]},{select[3]},{select[4]},{select[5]},{ft.fx},{ft.fy},{ft.fz},{ft.tx},{ft.ty},{ft.tz}," +
                        $"{max_threshold[0]},{max_threshold[1]},{max_threshold[2]},{max_threshold[3]},{max_threshold[4]},{max_threshold[5]},{min_threshold[0]},{min_threshold[1]},{min_threshold[2]},{min_threshold[3]},{min_threshold[4]},{min_threshold[5]}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }



        /**
 * @brief  恒力控制（简化版）
 * @param  [in] flag 0-关闭恒力控制，1-开启恒力控制
 * @param  [in] sensor_id 力传感器编号
 * @param  [in] select  选择六个自由度是否检测碰撞，0-不检测，1-检测
 * @param  [in] ft  碰撞力/扭矩，fx,fy,fz,tx,ty,tz
 * @param  [in] ft_pid 力pid参数，力矩pid参数
 * @param  [in] adj_sign 自适应启停控制，0-关闭，1-开启
 * @param  [in] ILC_sign ILC启停控制，0-停止，1-训练，2-实操
 * @param  [in] max_dis 最大调整距离，单位mm
 * @param  [in] max_ang 最大调整角度，单位deg
 * @param  [in] filter_Sign 滤波开启标志 0-关；1-开，默认关闭
 * @param  [in] posAdapt_sign 姿态顺应开启标志 0-关；1-开，默认关闭
 * @param  [in] isNoBlock 阻塞标志，0-阻塞；1-非阻塞
 * @return  错误码
 */
        public int FT_Control(byte flag, int sensor_id, byte[] select, ForceTorque ft, float[] ft_pid,
                             byte adj_sign, byte ILC_sign, float max_dis, float max_ang,
                             int filter_Sign, int posAdapt_sign, int isNoBlock)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            double[] M = new double[2] { 0.0, 0.0 };
            double[] B = new double[2] { 0.0, 0.0 };
            return FT_Control(flag, sensor_id, select, ft, ft_pid, adj_sign, ILC_sign, max_dis, max_ang,
                             M, B, 0.0, filter_Sign, posAdapt_sign, isNoBlock);
        }

        /**
         * @brief  恒力控制（带质量阻尼参数版）
         * @param  [in] flag 0-关闭恒力控制，1-开启恒力控制
         * @param  [in] sensor_id 力传感器编号
         * @param  [in] select  选择六个自由度是否检测碰撞，0-不检测，1-检测
         * @param  [in] ft  碰撞力/扭矩，fx,fy,fz,tx,ty,tz
         * @param  [in] ft_pid 力pid参数，力矩pid参数
         * @param  [in] adj_sign 自适应启停控制，0-关闭，1-开启
         * @param  [in] ILC_sign ILC启停控制，0-停止，1-训练，2-实操
         * @param  [in] max_dis 最大调整距离，单位mm
         * @param  [in] max_ang 最大调整角度，单位deg
         * @param  [in] M rx、ry质量参数[0.1-10]，默认0（内部会使用默认值2）
         * @param  [in] B rx、ry阻尼参数[0.1-50]，默认0（内部会使用默认值8）
         * @param  [in] polishRadio 打磨半径，单位mm
         * @param  [in] filter_Sign 滤波开启标志 0-关；1-开，默认关闭
         * @param  [in] posAdapt_sign 姿态顺应开启标志 0-关；1-开，默认关闭
         * @param  [in] isNoBlock 阻塞标志，0-阻塞；1-非阻塞
         * @return  错误码
         */
        public int FT_Control(byte flag, int sensor_id, byte[] select, ForceTorque ft, float[] ft_pid,
                             byte adj_sign, byte ILC_sign, float max_dis, float max_ang,
                             double[] M, double[] B, double polishRadio, int filter_Sign,
                             int posAdapt_sign, int isNoBlock)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            double[] threshold = new double[2] { 0.0, 0.0 };
            double[] adjustCoeff = new double[2] { 0.0, 0.0 };
            return FT_Control(flag, sensor_id, select, ft, ft_pid, adj_sign, ILC_sign, max_dis, max_ang,
                             M, B, threshold, adjustCoeff, polishRadio, filter_Sign, posAdapt_sign, isNoBlock);
        }

        /**
         * @brief  恒力控制（完整版）
         * @param  [in] flag 0-关闭恒力控制，1-开启恒力控制
         * @param  [in] sensor_id 力传感器编号
         * @param  [in] select  选择六个自由度是否检测碰撞，0-不检测，1-检测
         * @param  [in] ft  碰撞力/扭矩，fx,fy,fz,tx,ty,tz
         * @param  [in] ft_pid 力pid参数，力矩pid参数
         * @param  [in] adj_sign 自适应启停控制，0-关闭，1-开启
         * @param  [in] ILC_sign ILC启停控制，0-停止，1-训练，2-实操
         * @param  [in] max_dis 最大调整距离，单位mm
         * @param  [in] max_ang 最大调整角度，单位deg
         * @param  [in] M rx、ry质量参数[0.1-10]，默认2
         * @param  [in] B rx、ry阻尼参数[0.1-50]，默认8
         * @param  [in] threshold rx、ry启动阈值[0-10]，默认0.2
         * @param  [in] adjustCoeff rx、ry力矩调节系数[0-1]，默认1
         * @param  [in] polishRadio 打磨半径，单位mm
         * @param  [in] filter_Sign 滤波开启标志 0-关；1-开，默认关闭
         * @param  [in] posAdapt_sign 姿态顺应开启标志 0-关；1-开，默认关闭
         * @param  [in] isNoBlock 阻塞标志，0-阻塞；1-非阻塞
         * @return  错误码
         */
        public int FT_Control(byte flag, int sensor_id, byte[] select, ForceTorque ft, float[] ft_pid,byte adj_sign, byte ILC_sign, float max_dis, float max_ang,double[] M, double[] B, double[] threshold, double[] adjustCoeff,double polishRadio, int filter_Sign, int posAdapt_sign, int isNoBlock)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                // 准备数组参数
                int[] selectInt = new int[6] { select[0], select[1], select[2], select[3], select[4], select[5] };
                double[] ftArray = new double[6] { ft.fx, ft.fy, ft.fz, ft.tx, ft.ty, ft.tz };
                double[] pidArray = new double[6] { ft_pid[0], ft_pid[1], ft_pid[2], ft_pid[3], ft_pid[4], ft_pid[5] };

                // 合并M、B、threshold、adjustCoeff为一个8元素数组
                double[] mbArray = new double[8]
                {
            M[0], M[1],          // M[0], M[1]
            B[0], B[1],          // B[0], B[1]
            threshold[0], threshold[1],    // threshold[0], threshold[1]
            adjustCoeff[0], adjustCoeff[1] // adjustCoeff[0], adjustCoeff[1]
                };

                // 调用代理方法
                int rtn = proxy.FT_Control(
                    (int)flag,                    // 参数0
                    sensor_id,                    // 参数1
                    selectInt,                    // 参数2
                    ftArray,                      // 参数3
                    pidArray,                     // 参数4
                    (int)adj_sign,               // 参数5
                    (int)ILC_sign,               // 参数6
                    (double)max_dis,             // 参数7
                    (double)max_ang,             // 参数8
                    polishRadio,                  // 参数9
                    filter_Sign,                  // 参数10
                    posAdapt_sign,                // 参数11
                    mbArray,                      // 参数12
                    isNoBlock                     // 参数13
                );

                if (log != null)
                {
                    log.LogInfo($"FT_Control完整版调用返回: {rtn}");
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"FT_Control RPC异常: {ex.Message}");
                }

                if (IsSockComError())
                {
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        //      /**
        //    * @brief  恒力控制
        //    * @param  [in] flag 0-关闭恒力控制，1-开启恒力控制
        //    * @param  [in] sensor_id 力传感器编号
        //    * @param  [in] select  选择六个自由度是否检测碰撞，0-不检测，1-检测
        //    * @param  [in] ft  碰撞力/扭矩，fx,fy,fz,tx,ty,tz
        //    * @param  [in] ft_pid 力pid参数，力矩pid参数
        //    * @param  [in] adj_sign 自适应启停控制，0-关闭，1-开启
        //    * @param  [in] ILC_sign ILC启停控制， 0-停止，1-训练，2-实操
        //    * @param  [in] max_dis 最大调整距离，单位mm
        //    * @param  [in] max_ang 最大调整角度，单位deg
        //    * @param  [in] filter_Sign 滤波开启标志 0-关；1-开，默认关闭
        //    * @param  [in] posAdapt_sign 姿态顺应开启标志 0-关；1-开，默认关闭
        //    * @param  [in] isNoBlock 阻塞标志，0-阻塞；1-非阻塞
        //    * @return  错误码
        //    */
        //      public int FT_Control(byte flag, int sensor_id, byte[] select, ForceTorque ft, float[] ft_pid, byte adj_sign, byte ILC_sign, float max_dis, float max_ang, int filter_Sign, int posAdapt_sign, int isNoBlock)
        //      {
        //          double[] M = new double[2] { 0.0, 0.0 };
        //          double[] B = new double[2] { 0.0, 0.0 };
        //          return FT_Control(flag, sensor_id, select, ft, ft_pid, adj_sign, ILC_sign, max_dis, max_ang, M, B, 0.0, filter_Sign, posAdapt_sign, isNoBlock);
        //      }

        //      /**
        //* @brief  恒力控制
        //* @param  [in] flag 0-关闭恒力控制，1-开启恒力控制
        //* @param  [in] sensor_id 力传感器编号
        //* @param  [in] select  选择六个自由度是否检测碰撞，0-不检测，1-检测
        //* @param  [in] ft  碰撞力/扭矩，fx,fy,fz,tx,ty,tz
        //* @param  [in] ft_pid 力pid参数，力矩pid参数
        //* @param  [in] adj_sign 自适应启停控制，0-关闭，1-开启
        //* @param  [in] ILC_sign ILC启停控制， 0-停止，1-训练，2-实操
        //* @param  [in] max_dis 最大调整距离，单位mm
        //* @param  [in] max_ang 最大调整角度，单位deg
        //* @param  [in] M 质量参数
        //* @param  [in] B 阻尼参数
        //* @param  [in] polishRadio 打磨半径，单位mm
        //* @param  [in] filter_Sign 滤波开启标志 0-关；1-开，默认关闭
        //* @param  [in] posAdapt_sign 姿态顺应开启标志 0-关；1-开，默认关闭
        //* @param  [in] isNoBlock 阻塞标志，0-阻塞；1-非阻塞
        //* @return  错误码
        //*/
        //      public int FT_Control(byte flag, int sensor_id, byte[] select, ForceTorque ft, float[] ft_pid,
        //                     byte adj_sign, byte ILC_sign, float max_dis, float max_ang,
        //                     double[] M, double[] B, double polishRadio, int filter_Sign,
        //                     int posAdapt_sign, int isNoBlock)
        //      {
        //          if (IsSockComError())
        //          {
        //              return g_sock_com_err;
        //          }
        //          if (GetSafetyCode() != 0)
        //          {
        //              return GetSafetyCode();
        //          }

        //          try
        //          {
        //              // 准备数组参数
        //              int[] selectInt = new int[6] { select[0], select[1], select[2], select[3], select[4], select[5] };
        //              double[] ftArray = new double[6] { ft.fx, ft.fy, ft.fz, ft.tx, ft.ty, ft.tz };
        //              double[] pidArray = new double[6] { ft_pid[0], ft_pid[1], ft_pid[2], ft_pid[3], ft_pid[4], ft_pid[5] };
        //              double[] mbArray = new double[4] { M[0], M[1], B[0], B[1] };

        //              // 展开传递所有14个参数
        //              int rtn = proxy.FT_Control(
        //                  (int)flag,                    // 参数0
        //                  sensor_id,                    // 参数1
        //                  selectInt,                    // 参数2
        //                  ftArray,                      // 参数3
        //                  pidArray,                     // 参数4
        //                  (int)adj_sign,               // 参数5
        //                  (int)ILC_sign,               // 参数6
        //                  (double)max_dis,             // 参数7
        //                  (double)max_ang,             // 参数8
        //                  polishRadio,                  // 参数9
        //                  filter_Sign,                  // 参数10
        //                  posAdapt_sign,                // 参数11
        //                  mbArray,                      // 参数12
        //                  isNoBlock                     // 参数13
        //              );

        //              if (log != null)
        //              {
        //                  log.LogInfo($"FT_Control(" +
        //                      $"标志:{(int)flag}, 传感器ID:{sensor_id}, " +
        //                      $"选择:[{string.Join(",", selectInt)}], " +
        //                      $"力/扭矩:[{string.Join(",", ftArray)}], " +
        //                      $"PID:[{string.Join(",", pidArray)}], " +
        //                      $"自适应:{(int)adj_sign}, ILC:{(int)ILC_sign}, " +
        //                      $"最大距离:{(double)max_dis}, 最大角度:{(double)max_ang}, " +
        //                      $"打磨半径:{polishRadio}, 滤波:{filter_Sign}, " +
        //                      $"姿态顺应:{posAdapt_sign}, 质量阻尼:[{string.Join(",", mbArray)}], " +
        //                      $"非阻塞:{isNoBlock}" +
        //                      $") : {rtn}");
        //              }
        //              return rtn;
        //          }
        //          catch (Exception ex)
        //          {
        //              if (log != null)
        //              {
        //                  log.LogError($"FT_Control RPC exception: {ex.Message}");
        //              }

        //              if (IsSockComError())
        //              {
        //                  return g_sock_com_err;
        //              }
        //              else
        //              {
        //                  return (int)RobotError.ERR_SUCCESS;
        //              }
        //          }
        //      }

        /**
         * @brief  柔顺控制开启
         * @param  [in] p 位置调节系数或柔顺系数
         * @param  [in] force 柔顺开启力阈值，单位N
         * @return  错误码
         */
        public int FT_ComplianceStart(float p, float force)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FT_ComplianceStart(p, force);
                if (log != null)
                {
                    log.LogInfo($"FT_ComplianceStart({p},{force}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  柔顺控制关闭
         * @return  错误码
         */
        public int FT_ComplianceStop()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FT_ComplianceStop();
                if (log != null)
                {
                    log.LogInfo($"FT_ComplianceStop() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 负载辨识初始化
         * @return 错误码
         */
        public int LoadIdentifyDynFilterInit()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LoadIdentifyDynFilterInit();
                if (log != null)
                {
                    log.LogInfo($"LoadIdentifyDynFilterInit() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 负载辨识初始化
         * @return 错误码
         */
        public int LoadIdentifyDynVarInit()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LoadIdentifyDynVarInit();
                if (log != null)
                {
                    log.LogInfo($"LoadIdentifyDynVarInit() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 负载辨识主程序
         * @param [in] joint_torque 关节扭矩
         * @param [in] joint_pos 关节位置
         * @param [in] t 采样周期
         * @return 错误码
         */
        public int LoadIdentifyMain(double[] joint_torque, double[] joint_pos, double t)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LoadIdentifyMain(joint_torque, joint_pos, t);
                if (log != null)
                {
                    log.LogInfo($"LoadIdentifyMain({joint_torque[0]},{joint_torque[1]},{joint_torque[2]},{joint_torque[3]},{joint_torque[4]},{joint_torque[5]},{joint_pos[0]},{joint_pos[1]},{joint_pos[2]},{joint_pos[3]},{joint_pos[4]},{joint_pos[5]},{t}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief 获取负载辨识结果
         * @param [in] gain  
         * @param [out] weight 负载重量
         * @param [out] cog 负载质心
         * @return 错误码
         */
        public int LoadIdentifyGetResult(double[] gain, ref double weight, ref DescTran cog)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.LoadIdentifyGetResult(gain);
                if ((int)result[0] == 0)
                {
                    weight = (double)result[1];
                    cog.x = (double)result[2];
                    cog.y = (double)result[3];
                    cog.z = (double)result[4];
                }
                if (log != null)
                {
                    log.LogInfo($"LoadIdentifyGetResult(ref {weight},ref {cog.x},ref {cog.y},ref {cog.z}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 传动带启动、停止
         * @param [in] status 状态，1-启动，0-停止 
         * @return 错误码
         */
        public int ConveyorStartEnd(byte status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorStartEnd(status);
                if (log != null)
                {
                    log.LogInfo($"ConveyorStartEnd({status}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 记录IO检测点
         * @return 错误码
         */
        public int ConveyorPointIORecord()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorPointIORecord();
                if (log != null)
                {
                    log.LogInfo($"ConveyorPointIORecord() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 记录A点
         * @return 错误码
         */
        public int ConveyorPointARecord()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorPointARecord();
                if (log != null)
                {
                    log.LogInfo($"ConveyorPointARecord() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 记录参考点
         * @return 错误码
         */
        public int ConveyorRefPointRecord()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorRefPointRecord();
                if (log != null)
                {
                    log.LogInfo($"ConveyorRefPointRecord() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 记录B点
         * @return 错误码
         */
        public int ConveyorPointBRecord()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorPointBRecord();
                if (log != null)
                {
                    log.LogInfo($"ConveyorPointBRecord() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 传送带工件IO检测
         * @param [in] max_t 最大检测时间，单位ms
         * @return 错误码
         */
        public int ConveyorIODetect(int max_t)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorIODetect(max_t);
                if (log != null)
                {
                    log.LogInfo($"ConveyorIODetect({max_t}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取物体当前位置
         * @param [in] mode 1-跟踪抓取，2-跟踪运动，3-TPD跟踪
         * @return 错误码
         */
        public int ConveyorGetTrackData(int mode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorGetTrackData(mode);
                if (log != null)
                {
                    log.LogInfo($"ConveyorGetTrackData({mode}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 传动带跟踪开始
         * @param [in] status 状态，1-启动，0-停止 
         * @return 错误码
         */
        public int ConveyorTrackStart(byte status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorTrackStart(status);
                if (log != null)
                {
                    log.LogInfo($"ConveyorTrackStart({status}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 传动带跟踪停止
         * @return 错误码
         */
        public int ConveyorTrackEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorTrackEnd();
                if (log != null)
                {
                    log.LogInfo($"ConveyorTrackEnd() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 传动带参数配置
        * @param [in] para[0] 编码器通道 1~2
        * @param [in] para[1] 编码器转一圈的脉冲数
        * @param [in] para[2] 编码器转一圈传送带行走距离
        * @param [in] para[3] 工件坐标系编号 针对跟踪运动功能选择工件坐标系编号，跟踪抓取、TPD跟踪设为0
        * @param [in] para[4] 是否配视觉  0 不配  1 配
        * @param [in] para[5] 速度比  针对传送带跟踪抓取选项（1-100）  其他选项默认为1 
        * @return 错误码
        */

        public int ConveyorSetParam(int encChannel, int resolution, double lead, int wpAxis, int vision, double speedRadio, int followType=0, int startDis=0, int endDis=100)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                double[] param = new double[6] { encChannel, resolution, lead, wpAxis, vision, speedRadio };

                int rtn = proxy.ConveyorSetParam(param, followType, startDis, endDis);
                if (log != null)
                {
                    log.LogInfo($"ConveyorSetParam({encChannel},{resolution}),{lead},{wpAxis},{vision},{speedRadio},{followType},{startDis},{endDis} : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  传送带原地跟踪参数配置
         * @param  [in] trackMode 0-时间；1-距离；2-时间和距离任意满足一个
         * @param  [in] trackTime 跟踪时间，单位s
         * @param  [in] trackDis 跟踪距离
         * @return  错误码
         */
        public int SetStationaryTrackPara(int trackMode, double trackTime, int trackDis)
        {
            if (IsSockComError())
                return g_sock_com_err;

            try
            {
                int errcode = proxy.SetStationaryTrackPara(trackMode, trackTime, trackDis);
                if (errcode != 0)
                {
                    log?.LogError($"execute SetStationaryTrackPara fail {errcode}");
                    return errcode;
                }
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置传动带抓取点补偿
         * @param [in] cmp 补偿位置 double[3]{x, y, z}
         * @return 错误码
         */
        public int ConveyorCatchPointComp(double[] cmp)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorCatchPointComp(cmp);
                if (log != null)
                {
                    log.LogInfo($"ConveyorCatchPointComp({cmp} : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 直线运动
         * @param [in] status 状态，1-启动，0-停止 
         * * @param [in] name 运动点描述
         * @param [in] tool 工具坐标号，范围[0~14] 
         * @param [in] wobj 工件坐标号，范围[0~14] 
         * @param [in] vel 速度百分比，范围[0~100] 
         * @param [in] acc 加速度百分比，范围[0~100],暂不开放 
         * @param [in] ovl 速度缩放因子，范围[0~100] 
         * @param [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm  
         * @param [in] flag 用于焊接模式下，是否寻位 
         * @param [in] type 用于焊接模式下，板材类型
         * @return 错误码
         */
        public int ConveyorTrackMoveL(string name, int tool, int wobj, float vel, float acc, float ovl, float blendR, int flag, int type)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ConveyorTrackMoveL(name, tool, wobj, vel, acc, ovl, blendR, 0, 0);
                if (log != null)
                {
                    log.LogInfo($"ConveyorTrackMoveL({name},{tool},{wobj},{vel},{acc},{ovl},{blendR} : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 获取SSH公钥
         * @param [out] keygen 公钥
         * @return 错误码
         */
        public int GetSSHKeygen(ref string keygen)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetSSHKeygen();
                if ((int)result[0] == 0)
                {
                    keygen = (string)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetSSHKeygen(ref {keygen}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 计算指定路径下文件的MD5值
         * @param [in] file_path 文件路径包含文件名，默认Traj文件夹路径为:"/fruser/traj/",如"/fruser/traj/trajHelix_aima_1.txt"
         * @param [out] md5 文件MD5值
         * @return 错误码
         */
        public int ComputeFileMD5(string file_path, ref string md5)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.ComputeFileMD5(file_path);
                if ((int)result[0] == 0)
                {
                    md5 = (string)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputeFileMD5({file_path}, ref {md5}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 获取机器人急停状态
         * @param [out] state 急停状态，0-非急停，1-急停
         * @return 错误码  
         */
        public int GetRobotEmergencyStopState(ref byte state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                state = robot_state_pkg.EmergencyStop;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetRobotEmergencyStopState(ref {state}) : {errcode}");
            }
            return errcode;
        }

        /**
         * @brief 获取SDK与机器人的通讯状态
         * @param [out]  state 通讯状态，0-通讯正常，1-通讯异常
         */
        public int GetSDKComState(ref int state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                state = 0;
            }
            else if (g_sock_com_err == (int)RobotError.ERR_SOCKET_COM_FAILED)
            {
                state = 1;
            }
            if (log != null)
            {
                log.LogInfo($"GetSDKComState(ref {state}) : {errcode}");
            }
            return errcode;
        }


        /**
         * @brief 获取安全停止信号
         * @param [out]  si0_state 安全停止信号SI0，0-无效，1-有效
         * @param [out]  si1_state 安全停止信号SI1，0-无效，1-有效
         */
        public int GetSafetyStopState(ref byte si0_state, ref byte si1_state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            } 
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                si0_state = robot_state_pkg.safety_stop0_state;
                si1_state = robot_state_pkg.safety_stop1_state;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            if (log != null)
            {
                log.LogInfo($"GetSafetyStopState(ref {si0_state}, ref {si1_state}) : {errcode}");
            }
            return errcode;
        }

        /** 
        * @brief 获取机器人DH参数补偿值 
        * @param [out] dhCompensation 机器人DH参数补偿值(mm) [cmpstD1,cmpstA2,cmpstA3,cmpstD4,cmpstD5,cmpstD6]
        * @return 错误码 
        */
        public int GetDHCompensation(ref double[] dhCompensation)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetDHCompensation();
                if ((int)result[0] == 0)
                {
                    Console.WriteLine("wefaegag");
                    dhCompensation[0] = (double)result[1];
                    dhCompensation[1] = (double)result[2];
                    dhCompensation[2] = (double)result[3];
                    dhCompensation[3] = (double)result[4];
                    dhCompensation[4] = (double)result[5];
                    dhCompensation[5] = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"GetDHCompensation(ref {dhCompensation[0]},ref {dhCompensation[1]},ref {dhCompensation[2]},ref {dhCompensation[3]},ref {dhCompensation[4]},ref {dhCompensation[5]}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取机器人DH补偿模型
        * @param [out] mode 0-DH1.0；1-DH2.0
        * @return 错误码
        */
        public int GetDHCompenMode(ref int mode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetDHCompenMode();
                int errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    mode = Convert.ToInt32(result[1]);
                }
                else
                {
                    log?.LogError($"execute GetDHCompenMode fail {errcode}");
                }
                log?.LogInfo($"GetDHCompenMode(ref {mode}) : {errcode}");
                return errcode;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                log?.LogWarn($"RPC non-communication exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取机器人DH2.0参数
        * @param [out] d 连杆偏距(mm)
        * @param [out] a 连杆长度(mm)
        * @param [out] alpha 连杆扭角(°)
        * @param [out] beta 连杆偏角(°)
        * @param [out] theta 关节零位(°)
        * @return 错误码
        */
        public int GetDHAllParam(ref double[] d, ref double[] a, ref double[] alpha, ref double[] beta, ref double[] theta)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (d == null || a == null || alpha == null || beta == null || theta == null ||
                d.Length < 6 || a.Length < 6 || alpha.Length < 6 || beta.Length < 6 || theta.Length < 6)
            {
                log?.LogError("GetDHAllParam invalid output array, each array length must be at least 6");
                return (int)RobotError.ERR_PARAM_NUM;
            }

            try
            {
                object[] result = proxy.GetDHAllParam();
                int errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    string paramStr = (string)result[1];
                    string[] parS = paramStr.Split(',');
                    if (parS.Length != 30)
                    {
                        log?.LogError($"get DH all param size fail: {parS.Length}");
                        return -1;
                    }
                    for (int i = 0; i < 6; i++)
                    {
                        d[i] = double.Parse(parS[i]);
                        a[i] = double.Parse(parS[i + 6]);
                        alpha[i] = double.Parse(parS[i + 12]);
                        beta[i] = double.Parse(parS[i + 18]);
                        theta[i] = double.Parse(parS[i + 24]);
                    }
                }
                else
                {
                    log?.LogError($"execute GetDHAllParam fail {errcode}");
                }
                log?.LogInfo($"GetDHAllParam(ref d,ref a,ref alpha,ref beta,ref theta) : {errcode}");
                return errcode;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                log?.LogWarn($"RPC non-communication exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 下载点位表数据库 
         * @param [in] pointTableName 要下载的点位表名称    pointTable1.db
         * @param [in] saveFilePath 下载点位表的存储路径   C://test/
         * @return 错误码 
         */
        public int PointTableDownLoad(string pointTableName, string saveFilePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                //判断保存的文件路径是否存在
                if (!Directory.Exists(saveFilePath))
                {
                    return (int)RobotError.ERR_SAVE_FILE_PATH_NOT_FOUND;
                }
                int rtn = proxy.PointTableDownload(pointTableName);
                if (rtn == -1)
                {
                    return (int)RobotError.ERR_POINTTABLE_NOTFOUND;
                }
                else if (rtn != 0)
                {
                    return rtn;
                }

                IPAddress ipAddr = IPAddress.Parse(robot_ip);

                IPEndPoint ipEndPoint = new IPEndPoint(ipAddr, 20011);

                using (Socket client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {

                IAsyncResult connResult = client.BeginConnect(ipEndPoint, null, null);
                connResult.AsyncWaitHandle.WaitOne(2000, true);  //等待2秒

                client.ReceiveTimeout = 2000;
                client.SendTimeout = 2000;

                if (!connResult.IsCompleted)
                {
                    client.Close();
                    return (int)RobotError.ERR_OTHER;
                }
                byte[] totalbuffer = new byte[1024 * 1024 * 50];//50Mb
                int totalSize = 0;
                string recvMd5 = "";
                int recvSize = 0;
                bool findHeadFlag = false;

                while (true)
                {
                    byte[] buffer = new byte[1024];
                    int num = client.Receive(buffer);
                    if (num < 1)
                    {
                        return (int)RobotError.ERR_OTHER;
                    }

                    buffer.CopyTo(totalbuffer, totalSize);
                    totalSize += num;

                    if (!findHeadFlag && totalSize > 4 && Encoding.UTF8.GetString(totalbuffer, 0, 4) == "/f/b")
                    {
                        findHeadFlag = true;
                    }

                    if (findHeadFlag && totalSize > 12 + 32)
                    {
                        recvSize = int.Parse(Encoding.UTF8.GetString(totalbuffer, 4, 8));
                        recvMd5 = Encoding.UTF8.GetString(totalbuffer, 12, 32);
                    }

                    if (findHeadFlag && totalSize == recvSize)
                    {
                        break;
                    }
                }
                if (totalSize == 0)
                {
                    return (int)RobotError.ERR_OTHER;
                }

                byte[] fileBuffer = new byte[1024 * 1024 * 50];//最大50M
                fileBuffer = subBytes(totalbuffer, 12 + 32, totalSize - 16 - 32);
                using (FileStream fsWriter = new FileStream(saveFilePath + pointTableName, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fsWriter.Write(fileBuffer, 0, totalSize - 16 - 32);
                    fsWriter.Flush();
                }

                string checkMd5 = getMD5ByMD5CryptoService(saveFilePath + pointTableName).ToLower();
                if (checkMd5 == recvMd5)
                {
                    client.Send(System.Text.Encoding.Default.GetBytes("SUCCESS"));
                    if (log != null)
                    {
                        log.LogInfo($"PointTableDownLoad({pointTableName}, {saveFilePath}) : {"success"}");
                    }
                    return 0;
                }
                else
                {
                    client.Send(System.Text.Encoding.Default.GetBytes("FAIL"));
                    System.IO.File.Delete(saveFilePath + pointTableName);
                    if (log != null)
                    {
                        log.LogInfo($"PointTableDownLoad({pointTableName}, {saveFilePath}) : {"FAIL"}");
                    }
                    return (int)RobotError.ERR_OTHER;
                }
                }   // end using(Socket)
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 上传点位表数据库 
        * @param [in] pointTableFilePath 上传点位表的全路径名   C://test/pointTable1.db
        * @return 错误码 
        */
        public int PointTableUpLoad(string pointTableFilePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                //判断上传文件是否存在
                FileInfo fileInfo = new FileInfo(pointTableFilePath);
                if (!fileInfo.Exists)
                {
                    return (int)RobotError.ERR_UPLOAD_FILE_NOT_FOUND;
                }

                int totalSize = GetFileSize(pointTableFilePath) + 16 + 32;
                if (totalSize > MAX_UPLOAD_FILE_SIZE)
                {
                    Console.WriteLine("Files larger than 2 MB are not supported!");
                    return -1;
                }

                string pointTableName = Path.GetFileName(pointTableFilePath);

                int rtn = proxy.PointTableUpload(pointTableName);
                if (rtn != 0)
                {
                    return rtn;
                }

                IPAddress ipAddr = IPAddress.Parse(robot_ip);
                IPEndPoint ipEndPoint = new IPEndPoint(ipAddr, 20010);

                using (Socket client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {

                IAsyncResult connResult = client.BeginConnect(ipEndPoint, null, null);
                connResult.AsyncWaitHandle.WaitOne(2000, true);  //等待2秒

                if (!connResult.IsCompleted)
                {
                    client.Close();
                    return (int)RobotError.ERR_OTHER;
                }

                client.ReceiveTimeout = 2000;
                client.SendTimeout = 2000;

                string sendMd5 = getMD5ByMD5CryptoService(pointTableFilePath).ToLower();

                int num = client.Send(System.Text.Encoding.Default.GetBytes("/f/b" + totalSize.ToString("D8") + sendMd5));
                if (num < 1)
                {
                    return (int)RobotError.ERR_OTHER;
                }

                int fileLength;
                byte[] fileBytes;
                using (FileStream fs = new FileStream(pointTableFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    fileLength = (int)fs.Length;
                    fileBytes = new byte[fileLength];
                    fs.Read(fileBytes, 0, fileLength);
                }

                num = client.Send(fileBytes);
                if (num < 1)
                {
                    return (int)RobotError.ERR_OTHER;
                }

                num = client.Send(System.Text.Encoding.Default.GetBytes("/b/f"));
                if (num < 1)
                {
                    return (int)RobotError.ERR_OTHER;
                }

                byte[] resultBuf = new byte[1024];//最大50M
                num = client.Receive(resultBuf);
                if (num < 1)
                {
                    return (int)RobotError.ERR_OTHER;
                }
                if (Encoding.UTF8.GetString(resultBuf, 0, 7) == "SUCCESS")
                {
                    if (log != null)
                    {
                        log.LogInfo($"PointTableUpLoad({pointTableFilePath}) : {"success"}");
                    }
                    return (int)RobotError.ERR_SUCCESS;
                }
                else
                {
                    if (log != null)
                    {
                        log.LogInfo($"PointTableUpLoad({pointTableFilePath}) : {"fail"}");
                    }
                    return (int)RobotError.ERR_OTHER;
                }
                }   // end using(Socket)
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 切换点位表并应用
        * @param [in] pointTableName 要切换的点位表名称   "pointTable1.db"
        * @param [out] errorStr 切换点位表错误信息   
        * @return 错误码 
        */
        public int PointTableSwitch(string pointTableName, ref string errorStr)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.PointTableSwitch(pointTableName);//切换点位表
                if (rtn != 0)
                {
                    if (rtn == (int)RobotError.ERR_POINTTABLE_NOTFOUND)
                    {
                        errorStr = "PointTable not Found!";
                    }
                    else
                    {
                        errorStr = "not defined error";
                    }
                    if (log != null)
                    {
                        log.LogInfo($"PointTableSwitch({pointTableName}) : {errorStr}");
                    }

                }
                else
                {
                    Thread.Sleep(500);
                    errorStr = "success";
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /** 
        * @brief 点位表更新lua文件
        * @param [in] pointTableName 要切换的点位表名称   "pointTable1.db",当点位表为空，即""时，表示将lua程序更新为未应用点位表的初始程序
        * @param [in] luaFileName 要更新的lua文件名称   "testPointTable.lua"
        * @param [out] errorStr 切换点位表错误信息   
        * @return 错误码 
        */
        public int PointTableUpdateLua(string pointTableName, string luaFileName, ref string errorStr)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.PointTableSwitch(pointTableName);//切换点位表
                if (rtn != 0)
                {
                    if (rtn == (int)RobotError.ERR_POINTTABLE_NOTFOUND)
                    {
                        errorStr = "PointTable not Found!";
                    }
                    else
                    {
                        errorStr = "not defined error";
                    }
                    if (log != null)
                    {
                        log.LogInfo($"PointTableSwitch({pointTableName}) : {errorStr}");
                    }
                    return rtn;
                }

                Thread.Sleep(300);//切换点位表与更新lua程序之间在控制器里时异步的，为了保证切换后后端确实收到切换后的点位表名称，所以在更新前加点延时
                object[] result = proxy.PointTableUpdateLua(luaFileName);
                errorStr = (string)result[1];
                if (errorStr == "")
                {
                    errorStr = "fail to update lua,please inspect pointtable";
                }
                if (log != null)
                {
                    log.LogInfo($"PointTableUpdateLua({luaFileName}) : {errorStr}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 根据当前点位表更新当前lua程序 
        * @param [in] luaFileName 要更新的lua文件名 pointTable.lua
        * @param [out] errorStr 更新lua程序错误信息  成功：SUCCESS，其他：错误码
        * @return 错误码 
        */
        //public int PointTableUpdateLua(string luaFileName, ref string errorStr)
        //{
        //    if (IsSockComError())
        //    {
        //        return g_sock_com_err;
        //    }

        //    try
        //    {
        //        Thread.Sleep(300);//切换点位表与更新lua程序之间在控制器里时异步的，为了保证切换后后端确实收到切换后的点位表名称，所以在更新前加点延时
        //        object[] result = proxy.PointTableUpdateLua(luaFileName);
        //        errorStr = (string)result[1];
        //        if(errorStr == "")
        //        {
        //            errorStr = "fail to update lua,please inspect pointtable";
        //        }
        //        return (int)result[0];
        //    }
        //    catch
        //    {
        //        return (int)RobotError.ERR_RPC_ERROR;
        //    }
        //}




        private byte[] subBytes(byte[] src, int begin, int count)
        {
            byte[] bs = new byte[count];
            for (int i = begin; i < begin + count; i++)
            {
                bs[i - begin] = src[i];
            }
            return bs;
        }

        private string getMD5ByMD5CryptoService(string path)
        {
            if (!System.IO.File.Exists(path))
                throw new ArgumentException(string.Format("<{0}>, 不存在", path));
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (MD5CryptoServiceProvider md5Provider = new MD5CryptoServiceProvider())
            {
                byte[] buffer = md5Provider.ComputeHash(fs);
                string resule = BitConverter.ToString(buffer);
                return resule.Replace("-", "");
            }
        }


        private int GetFileSize(string sFullName)
        {
            long lSize = 0;
            if (System.IO.File.Exists(sFullName))
                lSize = new FileInfo(sFullName).Length;
            return (int)lSize;
        }

        /** 
        * @brief 获取机器人软件版本 
        * @param [out] robotModel 机器人型号
        * @param [out] webVersion web版本
        * @param [out] controllerVersion 控制器版本
        * @return 错误码 
        */
        public int GetSoftwareVersion(ref string robotModel, ref string webVersion, ref string controllerVersion)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetSoftwareVersion();
                if ((int)result[0] == 0)
                {
                    robotModel = (string)result[1];
                    webVersion = (string)result[2];
                    controllerVersion = (string)result[3];
                }

                if (log != null)
                {
                    log.LogInfo($"GetSoftwareVersion(ref {robotModel},ref {webVersion},ref {controllerVersion}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取机器人硬件版本 
         * @param [out] ctrlBoxBoardVersion 控制箱载板硬件版本
         * @param [out] driver1Version 驱动器1硬件版本
         * @param [out] driver1Version 驱动器2硬件版本
         * @param [out] driver1Version 驱动器3硬件版本
         * @param [out] driver1Version 驱动器4硬件版本
         * @param [out] driver1Version 驱动器5硬件版本
         * @param [out] driver1Version 驱动器6硬件版本
         * @param [out] endBoardVersion 末端板硬件版本
         * @return 错误码 
         */
        public int GetHardwareVersion(ref string ctrlBoxBoardVersion, ref string driver1Version, ref string driver2Version, ref string driver3Version,
                    ref string driver4Version, ref string driver5Version, ref string driver6Version, ref string endBoardVersion)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetSlaveHardVersion();
                if ((int)result[0] == 0)
                {
                    ctrlBoxBoardVersion = (string)result[1];
                    driver1Version = (string)result[2];
                    driver2Version = (string)result[3];
                    driver3Version = (string)result[4];
                    driver4Version = (string)result[5];
                    driver5Version = (string)result[6];
                    driver6Version = (string)result[7];
                    endBoardVersion = (string)result[8];
                }
                if (log != null)
                {
                    log.LogInfo($"GetSlaveHardVersion(ref {ctrlBoxBoardVersion},ref {driver1Version},ref {driver2Version},ref {driver3Version},ref {driver4Version},ref {driver5Version},ref {driver6Version},ref {endBoardVersion}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取机器人固件版本 
         * @param [out] ctrlBoxBoardVersion 控制箱载板固件版本
         * @param [out] driver1Version 驱动器1固件版本
         * @param [out] driver1Version 驱动器2固件版本
         * @param [out] driver1Version 驱动器3固件版本
         * @param [out] driver1Version 驱动器4固件版本
         * @param [out] driver1Version 驱动器5固件版本
         * @param [out] driver1Version 驱动器6固件版本
         * @param [out] endBoardVersion 末端板固件版本
         * @return 错误码 
         */
        public int GetFirmwareVersion(ref string ctrlBoxBoardVersion, ref string driver1Version, ref string driver2Version, ref string driver3Version,
                    ref string driver4Version, ref string driver5Version, ref string driver6Version, ref string endBoardVersion)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetSlaveFirmVersion();
                if ((int)result[0] == 0)
                {
                    ctrlBoxBoardVersion = (string)result[1];
                    driver1Version = (string)result[2];
                    driver2Version = (string)result[3];
                    driver3Version = (string)result[4];
                    driver4Version = (string)result[5];
                    driver5Version = (string)result[6];
                    driver6Version = (string)result[7];
                    endBoardVersion = (string)result[8];
                }
                if (log != null)
                {
                    log.LogInfo($"GetSlaveFirmVersion(ref {ctrlBoxBoardVersion},ref {driver1Version},ref {driver2Version},ref {driver3Version},ref {driver4Version},ref {driver5Version},ref {driver6Version},ref {endBoardVersion}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 焊接开始 
         * @param [in] ioType io类型 0-控制器IO； 1-扩展IO
         * @param [in] arcNum 焊机配置文件编号
         * @param [in] timeout 起弧超时时间
         * @return 错误码 
         */
        public int ARCStart(int ioType, int arcNum, int timeout)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ARCStart(ioType, arcNum, timeout);
                if (log != null)
                {
                    log.LogInfo($"ARCStart({ioType},{arcNum},{timeout}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 焊接结束
         * @param [in] ioType io类型 0-控制器IO； 1-扩展IO
         * @param [in] arcNum 焊机配置文件编号
         * @param [in] timeout 熄弧超时时间
         * @return 错误码 
         */
        public int ARCEnd(int ioType, int arcNum, int timeout)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ARCEnd(ioType, arcNum, timeout);
                if (log != null)
                {
                    log.LogInfo($"ARCEnd({ioType},{arcNum},{timeout}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 设置焊接电流与输出模拟量对应关系
         * @param [in] currentMin 焊接电流-模拟量输出线性关系左侧点电流值(A)
         * @param [in] currentMax 焊接电流-模拟量输出线性关系右侧点电流值(A)
         * @param [in] outputVoltageMin 焊接电流-模拟量输出线性关系左侧点模拟量输出电压值(V)
         * @param [in] outputVoltageMax 焊接电流-模拟量输出线性关系右侧点模拟量输出电压值(V)
         * @param [in] AOIndex 焊接电流模拟量输出端口
         * @return 错误码 
         */
        public int WeldingSetCurrentRelation(double currentMin, double currentMax, double outputVoltageMin, double outputVoltageMax, int AOIndex = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WeldingSetCurrentRelation(currentMin, currentMax, outputVoltageMin, outputVoltageMax, AOIndex);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCurrentRelation({currentMin},{currentMax},{outputVoltageMin},{outputVoltageMax}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 设置焊接电压与输出模拟量对应关系
         * @param [in] weldVoltageMin 焊接电压-模拟量输出线性关系左侧点焊接电压值(A)
         * @param [in] weldVoltageMax 焊接电压-模拟量输出线性关系右侧点焊接电压值(A)
         * @param [in] outputVoltageMin 焊接电压-模拟量输出线性关系左侧点模拟量输出电压值(V)
         * @param [in] outputVoltageMax 焊接电压-模拟量输出线性关系右侧点模拟量输出电压值(V)
         * @param [in] AOIndex 焊接电压模拟量输出端口
         * @return 错误码 
         */
        public int WeldingSetVoltageRelation(double weldVoltageMin, double weldVoltageMax, double outputVoltageMin, double outputVoltageMax, int AOIndex = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WeldingSetVoltageRelation(weldVoltageMin, weldVoltageMax, outputVoltageMin, outputVoltageMax, AOIndex);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetVoltageRelation({weldVoltageMin},{weldVoltageMax},{outputVoltageMin},{outputVoltageMax}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取焊接电流与输出模拟量对应关系
         * @param [out] currentMin 焊接电流-模拟量输出线性关系左侧点电流值(A)
         * @param [out] currentMax 焊接电流-模拟量输出线性关系右侧点电流值(A)
         * @param [out] outputVoltageMin 焊接电流-模拟量输出线性关系左侧点模拟量输出电压值(V)
         * @param [out] outputVoltageMax 焊接电流-模拟量输出线性关系右侧点模拟量输出电压值(V)
         * @param [out] AOIndex 焊接电流模拟量输出端口
         * @return 错误码 
         */
        public int WeldingGetCurrentRelation(ref double currentMin, ref double currentMax, ref double outputVoltageMin, ref double outputVoltageMax, ref int AOIndex)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.WeldingGetCurrentRelation();
                if ((int)result[0] == 0)
                {
                    currentMin = (double)result[1];
                    currentMax = (double)result[2];
                    outputVoltageMin = (double)result[3];
                    outputVoltageMax = (double)result[4];
                    AOIndex = (int)result[5];
                }
                if (log != null)
                {
                    log.LogInfo($"WeldingGetCurrentRelation(ref {currentMin},ref {currentMax},ref {outputVoltageMin},ref {outputVoltageMax},ref {AOIndex}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取焊接电压与输出模拟量对应关系
         * @param [out] weldVoltageMin 焊接电压-模拟量输出线性关系左侧点焊接电压值(A)
         * @param [out] weldVoltageMax 焊接电压-模拟量输出线性关系右侧点焊接电压值(A)
         * @param [out] outputVoltageMin 焊接电压-模拟量输出线性关系左侧点模拟量输出电压值(V)
         * @param [out] outputVoltageMax 焊接电压-模拟量输出线性关系右侧点模拟量输出电压值(V)
         * @param [out] AOIndex 焊接电压模拟量输出端口
         * @return 错误码 
         */
        public int WeldingGetVoltageRelation(ref double weldVoltageMin, ref double weldVoltageMax, ref double outputVoltageMin, ref double outputVoltageMax, ref int AOIndex)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.WeldingGetVoltageRelation();
                if ((int)result[0] == 0)
                {
                    weldVoltageMin = (double)result[1];
                    weldVoltageMax = (double)result[2];
                    outputVoltageMin = (double)result[3];
                    outputVoltageMax = (double)result[4];
                    AOIndex = (int)result[5];
                }
                if (log != null)
                {
                    log.LogInfo($"WeldingGetVoltageRelation(ref {weldVoltageMin},ref {weldVoltageMax},ref {outputVoltageMin},ref {outputVoltageMax},ref {AOIndex}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 设置焊接电流
         * @param [in] ioType 控制IO类型 0-控制箱IO；1-扩展IO
         * @param [in] current 焊接电流值(A)
         * @param [in] AOIndex 焊接电流控制箱模拟量输出端口(0-1)
         * @param [in] blend 是否平滑 0-不平滑；1-平滑
         * @return 错误码 
         */
        public int WeldingSetCurrent(int ioType, double current, int AOIndex, int blend = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WeldingSetCurrent(ioType, current, AOIndex, blend);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCurrent({ioType},{current},{AOIndex},{blend}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 设置焊接电压
         * @param [in] ioType 控制IO类型 0-控制箱IO；1-扩展IO
         * @param [in] voltage 焊接电压值(A)
         * @param [in] AOIndex 焊接电压控制箱模拟量输出端口(0-1)
         * @param [in] blend 是否平滑 0-不平滑；1-平滑
         * @return 错误码 
         */
        public int WeldingSetVoltage(int ioType, double voltage, int AOIndex, int blend = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WeldingSetVoltage(ioType, voltage, AOIndex, blend);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetVoltage({ioType},{voltage},{AOIndex},{blend}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
           * @brief 设置摆动参数
           * @param [in] weaveNum 摆焊参数配置编号
           * @param [in] weaveType 摆动类型 0-平面三角波摆动；1-垂直L型三角波摆动；2-顺时针圆形摆动；3-逆时针圆形摆动；4-平面正弦波摆动；5-垂直L型正弦波摆动；6-垂直三角波摆动；7-垂直正弦波摆动
           * @param [in] weaveFrequency 摆动频率(Hz)
           * @param [in] weaveIncStayTime 等待模式 0-周期不包含等待时间；1-周期包含等待时间
           * @param [in] weaveRange 摆动幅度(mm)
           * @param [in] weaveLeftRange 垂直三角摆动左弦长度(mm)
           * @param [in] weaveRightRange 垂直三角摆动右弦长度(mm)
           * @param [in] additionalStayTime 垂直三角摆动垂三角点停留时间(mm)
           * @param [in] weaveLeftStayTime 摆动左停留时间(ms)
           * @param [in] weaveRightStayTime 摆动右停留时间(ms)
           * @param [in] weaveCircleRadio 圆形摆动-回调比率(0-100%)
           * @param [in] weaveStationary 摆动位置等待，0-等待时间内位置继续移动；1-等待时间内位置静止
           * @param [in] weaveYawAngle 摆动方向方位角(绕摆动Z轴旋转)，单位°
           * @param [in] weaveRotAngle 摆动方向侧倾角(绕摆动X轴偏转)，单位°[-180-180]，默认0
           * @param [in] weavePendulumLength 摇枪摆动的摆长，单位mm，默认0(不启用摇枪摆动)
           * @param [in] weavePendulumAngle 摇枪摆动的摆角，单位°，默认0(不启用摇枪摆动)
           * @return 错误码 
           */
        public int WeaveSetPara(int weaveNum, int weaveType, double weaveFrequency, int weaveIncStayTime, double weaveRange, double weaveLeftRange, double weaveRightRange, int additionalStayTime, int weaveLeftStayTime, int weaveRightStayTime, int weaveCircleRadio, int weaveStationary, double weaveYawAngle, double weaveRotAngle = 0, double weavePendulumLength = 0, double weavePendulumAngle = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn;
                // 摆长/摆角均为默认值0时沿用14参数接口，兼容未升级固件的控制器；
                // 只有实际启用摇枪摆动时才下发16参数
                if (weavePendulumLength == 0 && weavePendulumAngle == 0)
                {
                    rtn = proxy.WeaveSetPara(weaveNum, weaveType, weaveFrequency, weaveIncStayTime, weaveRange, weaveLeftRange, weaveRightRange, additionalStayTime, weaveLeftStayTime, weaveRightStayTime, weaveCircleRadio, weaveStationary, weaveYawAngle, weaveRotAngle);
                }
                else
                {
                    rtn = proxy.WeaveSetParaEx(weaveNum, weaveType, weaveFrequency, weaveIncStayTime, weaveRange, weaveLeftRange, weaveRightRange, additionalStayTime, weaveLeftStayTime, weaveRightStayTime, weaveCircleRadio, weaveStationary, weaveYawAngle, weaveRotAngle, weavePendulumLength, weavePendulumAngle);
                }
                if (log != null)
                {
                    log.LogInfo($"WeaveSetPara({weaveNum},{weaveType},{weaveFrequency},{weaveIncStayTime},{weaveRange},{weaveLeftRange}, {weaveRightRange}, {additionalStayTime},{weaveLeftStayTime},{weaveRightStayTime},{weaveCircleRadio},{weaveStationary}, {weaveYawAngle},{weaveRotAngle},{weavePendulumLength},{weavePendulumAngle})) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 即时设置摆动参数
         * @param [in] weaveNum 摆焊参数配置编号
         * @param [in] weaveType 摆动类型 0-平面三角波摆动；1-垂直L型三角波摆动；2-顺时针圆形摆动；3-逆时针圆形摆动；4-平面正弦波摆动；5-垂直L型正弦波摆动；6-垂直三角波摆动；7-垂直正弦波摆动
         * @param [in] weaveFrequency 摆动频率(Hz)
         * @param [in] weaveIncStayTime 等待模式 0-周期不包含等待时间；1-周期包含等待时间
         * @param [in] weaveRange 摆动幅度(mm)
         * @param [in] weaveLeftStayTime 摆动左停留时间(ms)
         * @param [in] weaveRightStayTime 摆动右停留时间(ms)
         * @param [in] weaveCircleRadio 圆形摆动-回调比率(0-100%)
         * @param [in] weaveStationary 摆动位置等待，0-等待时间内位置继续移动；1-等待时间内位置静止
         * @return 错误码 
         */
        public int WeaveOnlineSetPara(int weaveNum, int weaveType, double weaveFrequency, int weaveIncStayTime, double weaveRange, int weaveLeftStayTime, int weaveRightStayTime, int weaveCircleRadio, int weaveStationary)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WeaveOnlineSetPara(weaveNum, weaveType, weaveFrequency, weaveIncStayTime, weaveRange, weaveLeftStayTime, weaveRightStayTime, weaveCircleRadio, weaveStationary);
                if (log != null)
                {
                    log.LogInfo($"WeaveOnlineSetPara({weaveNum},{weaveType},{weaveFrequency},{weaveIncStayTime},{weaveRange},{weaveLeftStayTime},{weaveRightStayTime},{weaveCircleRadio},{weaveStationary}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 摆动开始
         * @param [in] weaveNum 摆焊参数配置编号
         * @return 错误码 
         */
        public int WeaveStart(int weaveNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WeaveStart(weaveNum);
                if (log != null)
                {
                    log.LogInfo($"WeaveStart({weaveNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 摆动结束
         * @param [in] weaveNum 摆焊参数配置编号
         * @return 错误码 
         */
        public int WeaveEnd(int weaveNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.WeaveEnd(weaveNum);
                if (log != null)
                {
                    log.LogInfo($"WeaveEnd({weaveNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 正向送丝
         * @param [in] ioType io类型  0-控制器IO；1-扩展IO
         * @param [in] wireFeed 送丝控制  0-停止送丝；1-送丝
         * @return 错误码 
         */
        public int SetForwardWireFeed(int ioType, int wireFeed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetForwardWireFeed(ioType, wireFeed);
                if (log != null)
                {
                    log.LogInfo($"SetForwardWireFeed({ioType},{wireFeed}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 反向送丝
         * @param [in] ioType io类型  0-控制器IO；1-扩展IO
         * @param [in] wireFeed 送丝控制  0-停止送丝；1-送丝
         * @return 错误码 
         */
        public int SetReverseWireFeed(int ioType, int wireFeed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetReverseWireFeed(ioType, wireFeed);
                if (log != null)
                {
                    log.LogInfo($"SetReverseWireFeed({ioType},{wireFeed}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 送气
         * @param [in] ioType io类型  0-控制器IO；1-扩展IO
         * @param [in] airControl 送气控制  0-停止送气；1-送气
         * @return 错误码 
         */
        public int SetAspirated(int ioType, int airControl)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetAspirated(ioType, airControl);
                if (log != null)
                {
                    log.LogInfo($"SetAspirated({ioType},{airControl}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 段焊开始
        * @param [in] startDesePos 起始点笛卡尔位置
        * @param [in] endDesePos 结束点笛卡尔位姿
        * @param [in] startJPos 起始点关节位姿
        * @param [in] endJPos 结束点关节位姿
        * @param [in] weldLength 焊接段长度(mm)
        * @param [in] noWeldLength 非焊接段长度(mm)
        * @param [in] weldIOType 焊接IO类型(0-控制箱IO；1-扩展IO)
        * @param [in] arcNum 焊机配置文件编号
        * @param [in] weldTimeout 起/收弧超时时间
        * @param [in] isWeave 是否摆动
        * @param [in] weaveNum 摆焊参数配置编号
        * @param [in] tool 工具号
        * @param [in] user 工件号
        * @param [in] vel  速度百分比，范围[0~100]
        * @param [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param [in] ovl  速度缩放因子，范围[0~100]
        * @param [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm	 
        * @param [in] epos  扩展轴位置，单位mm
        * @param [in] search  0-不焊丝寻位，1-焊丝寻位
        * @param [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param [in] offset_pos  位姿偏移量
        * @return 错误码 
        */
        public int SegmentWeldStart(DescPose startDesePos, DescPose endDesePos, JointPos startJPos, JointPos endJPos, double weldLength, double noWeldLength, int weldIOType,
            int arcNum, int weldTimeout, bool isWeave, int weaveNum, int tool, int user, float vel, float acc, float ovl, float blendR, ExaxisPos epos, byte search, byte offset_flag, DescPose offset_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = 0;
                //获取起点到终点之间的距离和各方向角度余弦值
                object[] result = proxy.GetSegWeldDisDir(startDesePos.tran.x, startDesePos.tran.y, startDesePos.tran.z, endDesePos.tran.x, endDesePos.tran.y, endDesePos.tran.z);
                if ((int)result[0] != 0)
                {
                    return (int)result[0];
                }

                double distance = (double)result[1];
                double directionX = (double)result[2];
                double directionY = (double)result[3];
                double directionZ = (double)result[4];

                rtn = MoveJ(startJPos, startDesePos, tool, user, vel, acc, ovl, epos, -1, offset_flag, offset_pos);
                if (rtn != 0)
                {
                    return rtn;
                }
                int weldNum = 0;
                int noWeldNum = 0;
                int i = 0;
                while (i < (int)(distance / (weldLength + noWeldLength)) * 2 + 2)
                {
                    Console.WriteLine("efeses");
                    if (i % 2 == 0)
                    {
                        weldNum += 1;
                        if (weldNum * weldLength + noWeldNum * noWeldLength > distance)
                        {
                           
                            DescPose endOffPos = new DescPose(0, 0, 0, 0, 0, 0);
                            DescPose tmpWeldDesc = new DescPose(0, 0, 0, 0, 0, 0);
                            JointPos tmpJoint = new JointPos(0, 0, 0, 0, 0, 0);
                            int tmpTool = 0;
                            int tmpUser = 0;
                            rtn = GetSegmentWeldPoint(startDesePos, endDesePos, distance, ref tmpWeldDesc, ref tmpJoint, ref tmpTool, ref tmpUser);
                            if (rtn != 0) //起弧前要先计算一下焊接点，
                            {
                                return rtn;
                            }
                            rtn = ARCStart(weldIOType, arcNum, weldTimeout);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                            if (isWeave)
                            {
                                rtn = WeaveStart(weaveNum);
                                if (rtn != 0)
                                {
                                    return rtn;
                                }
                            }
                            rtn = MoveL(endJPos, endDesePos, tmpTool, tmpUser, vel, acc, ovl, blendR, epos, search, 0, endOffPos, 0,0,10);
                            if (rtn != 0)
                            {
                                ARCEnd(weldIOType, arcNum, weldTimeout);
                                if (isWeave)
                                {
                                    rtn = WeaveEnd(weaveNum);
                                    if (rtn != 0)
                                    {
                                        return rtn;
                                    }
                                }
                                return rtn;
                            }
                            rtn = ARCEnd(weldIOType, arcNum, weldTimeout);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                            if (isWeave)
                            {
                                rtn = WeaveEnd(weaveNum);
                                if (rtn != 0)
                                {
                                    return rtn;
                                }
                            }
                            break;
                        }
                        else
                        {
                            DescPose endOffPos = new DescPose(0, 0, 0, 0, 0, 0);
                            DescPose tmpWeldDesc = new DescPose(0, 0, 0, 0, 0, 0);
                            JointPos tmpJoint = new JointPos(0, 0, 0, 0, 0, 0);
                            int tmpTool = 0;
                            int tmpUser = 0;
                            rtn = GetSegmentWeldPoint(startDesePos, endDesePos, weldNum * weldLength + noWeldNum * noWeldLength, ref tmpWeldDesc, ref tmpJoint, ref tmpTool, ref tmpUser);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                            rtn = ARCStart(weldIOType, arcNum, weldTimeout);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                            if (isWeave)
                            {
                                rtn = WeaveStart(weaveNum);
                                if (rtn != 0)
                                {
                                    return rtn;
                                }
                            }
                            rtn = MoveL(tmpJoint, tmpWeldDesc, tmpTool, tmpUser, vel, acc, ovl, blendR, epos, search, 0, endOffPos,0);
                            if (rtn != 0)
                            {
                                ARCEnd(weldIOType, arcNum, weldTimeout);
                                if (isWeave)
                                {
                                    rtn = WeaveEnd(weaveNum);
                                    if (rtn != 0)
                                    {
                                        return rtn;
                                    }
                                }
                                return rtn;
                            }
                            rtn = ARCEnd(weldIOType, arcNum, weldTimeout);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                            if (isWeave)
                            {
                                rtn = WeaveEnd(weaveNum);
                                if (rtn != 0)
                                {
                                    return rtn;
                                }
                            }
                        }
                    }
                    else
                    {
                        noWeldNum += 1;
                        if (weldNum * weldLength + noWeldNum * noWeldLength > distance)
                        {
                            DescPose endOffPos = new DescPose(0, 0, 0, 0, 0, 0);
                            DescPose tmpWeldDesc = new DescPose(0, 0, 0, 0, 0, 0);
                            JointPos tmpJoint = new JointPos(0, 0, 0, 0, 0, 0);
                            int tmpTool = 0;
                            int tmpUser = 0;
                            rtn = GetSegmentWeldPoint(startDesePos, endDesePos, distance, ref tmpWeldDesc, ref tmpJoint, ref tmpTool, ref tmpUser);
                            rtn = MoveL(tmpJoint, tmpWeldDesc, tmpTool, tmpUser, vel, acc, ovl, blendR, epos, search, 0, endOffPos, 0);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                            break;
                        }
                        else
                        {
                            DescPose endOffPos = new DescPose(0, 0, 0, 0, 0, 0);
                            DescPose tmpWeldDesc = new DescPose(0, 0, 0, 0, 0, 0);
                            JointPos tmpJoint = new JointPos(0, 0, 0, 0, 0, 0);
                            int tmpTool = 0;
                            int tmpUser = 0;
                            rtn = GetSegmentWeldPoint(startDesePos, endDesePos, weldNum * weldLength + noWeldNum * noWeldLength, ref tmpWeldDesc, ref tmpJoint, ref tmpTool, ref tmpUser);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                            rtn = MoveL(tmpJoint, tmpWeldDesc, tmpTool, tmpUser, vel, acc, ovl, blendR, epos, search, 0, endOffPos,0);
                            if (rtn != 0)
                            {
                                return rtn;
                            }
                        }
                    }
                    i++;
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        ///** 
        // * @brief CI功能配置
        // * @param [in] CIConfig CI配置 CIConfig[0] - CIConfig[7]表示CI0-CI7的功能配置 0-无配置；1-起弧成功；2-焊机准备；3-传送带检测；4-暂停；5-恢复；6-启动
        // * 7-停止；8-暂停/恢复；9-启动/停止；10-脚踏拖动；11-移至作业原点；12-手自动切换；13-焊丝寻位成功；14-运动中断；15-启动主程序；16-启动倒带；17-启动确认；
        // * 18-激光检测信号X；19-激光检测信号Y；20-外部急停输入信号1；21-外部急停输入信号2；22-一级缩减模式；23-二级缩减模式；24-三级缩减模式(停止)；25-恢复焊接；26-终止焊接
        // * @return 错误码 
        // */
        //public int SetDIConfig(int[] CIConfig)
        //{
        //    if (IsSockComError())
        //    {
        //        return g_sock_com_err;
        //    }

        //    string configStr = $"SetDIConfig({CIConfig[0]},{CIConfig[1]},{CIConfig[2]},{CIConfig[3]},{CIConfig[4]},{CIConfig[5]},{CIConfig[6]},{CIConfig[7]})";
        //    int configLength = configStr.Length;

        //    while (is_sendcmd == true) //说明当前正在处理上一条指令
        //    {
        //        Thread.Sleep(10);
        //    }

        //    g_sendbuf = $"/f/bIII{ResumeMotionCnt}III323III{configLength}III{configStr}III/b/f";
        //    if (log != null)
        //    {
        //        log.LogInfo($"SetDIConfig({configStr}) : {g_sock_com_err}");
        //    }
        //    ResumeMotionCnt++;
        //    is_sendcmd = true;
        //    return 0;
        //}

        ///** 
        // * @brief CI输入有效电平配置
        // * @param [in] CIConfig CI配置 CIConfig[0] - CIConfig[7]表示CI0-CI7的功能配置 0-高电平有效；1-低电平有效
        // * @return 错误码 
        // */
        //public int SetDIConfigLevel(int[] CILevelConfig)
        //{
        //    if (IsSockComError())
        //    {
        //        return g_sock_com_err;
        //    }

        //    string configStr = $"SetDIConfigLevel({CILevelConfig[0]},{CILevelConfig[1]},{CILevelConfig[2]},{CILevelConfig[3]},{CILevelConfig[4]},{CILevelConfig[5]},{CILevelConfig[6]},{CILevelConfig[7]})";
        //    int configLength = configStr.Length;

        //    while (is_sendcmd == true) //说明当前正在处理上一条指令
        //    {
        //        Thread.Sleep(10);
        //    }

        //    g_sendbuf = $"/f/bIII{ResumeMotionCnt}III335III{configLength}III{configStr}III/b/f";
        //    if (log != null)
        //    {
        //        log.LogInfo($"SetDIConfig({configStr}) : {g_sock_com_err}");
        //    }
        //    ResumeMotionCnt++;
        //    is_sendcmd = true;
        //    return 0;
        //}

        private int SegmentWeldEnd(int ioType, int arcNum, int timeout)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = ARCEnd(ioType, arcNum, timeout);
                if (rtn != 0)
                {
                    return rtn;
                }
                rtn = StopMotion();
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
	     * @brief 初始化日志参数
	     * @param [in] logType：输出模式，DIRECT-直接输出；BUFFER-缓冲输出；ASYNC-异步输出
	     * @param [in] logLevel：日志过滤等级，ERROR-错误；WARNING-警告;INFO-信息；DEBUG-调试
	     * @param [in] filePath: 文件保存路径，如“D://Log/”
	     * @param [in] saveFileNum：保存文件个数，同时超出保存文件个数和保存文件天数的文件将被删除
	     * @param [in] saveDays: 保存文件天数，同时超出保存文件个数和保存文件天数的文件将被删除
	     * @return 错误码
	     */
        public int LoggerInit(FrLogType logType = FrLogType.DIRECT, FrLogLevel logLevel = FrLogLevel.INFO, string filePath = "", int saveFileNum = 10, int saveDays = 10)
        {
            if (log != null)
            {
                log.LogInfo($"log has already inited");
                return 0;
            }
            if (!Directory.Exists(filePath))
            {
                return -6;
            }

            if (saveDays < 1)
            {
                return 4;
            }

            log = new Log(logType, logLevel, filePath, saveFileNum, saveDays);
            if (log != null)
            {
                log.LogInfo($"LoggerInit({logType},{logLevel},{filePath},{saveFileNum},{saveDays}) : {0}");
                _cndeClient.SetLog(log);
            }
            return 0;
        }

        /**
         * @brief 设置日志过滤等级;
         * @param [in] logLevel: 日志过滤等级，ERROR-错误；WARNING-警告;INFO-信息；DEBUG-调试
         * @return 错误码
         */
        public int SetLoggerLevel(FrLogLevel logLevel)
        {
            if (log != null)
            {
                log.SetLogLevel(logLevel);
            }
            if (log != null)
            {
                log.LogInfo($"SetLogLevel({logLevel}) : {0}");
            }
            return 0;
        }


        private bool IsSockComError()
        {

            //while (sock_cli_state.GetReconnState() && sock_cli_cmd.GetReconnState())
            //while (_cndeClient.GetReconnectState() || sock_cli_cmd.GetReconnState())
            while ((_cndeClient != null && _cndeClient.GetReconnectState()) ||
                    (sock_cli_cmd != null && sock_cli_cmd.GetReconnState()))
            {
                //如果正在重连，就等待重连结果
                Thread.Sleep(100);
            }
            if (g_sock_com_err != (int)RobotError.ERR_SUCCESS)
            {
                if (log != null)
                {
                    log.LogError($"sdk socket error {g_sock_com_err}");
                }
                return true;
            }
            else
            {
                return false;
            }
        }

        /** 
         * @brief 下载文件 
         * @param [in] fileType 文件类型    0-lua文件
         * @param [in] fileName 文件名称    “test.lua”
         * @param [in] saveFilePath 保存文件路径    “C：//test/”
         * @return 错误码 
         */
        private int FileDownLoad(int fileType, string fileName, string saveFilePath)
        {
            // 1. 检查Socket连接状态
            if (IsSockComError())
            {
                if (log != null) log.LogError("Socket通信异常");
                return g_sock_com_err;
            }
            try
            {
                // 2. 参数有效性检查
                if (string.IsNullOrEmpty(fileName))
                {
                    if (log != null) log.LogError("文件名不能为空");
                    return (int)RobotError.ERR_FILE_NAME;
                }

                if (string.IsNullOrEmpty(saveFilePath))
                {
                    if (log != null) log.LogError("保存路径不能为空");
                    return (int)RobotError.ERR_SAVE_FILE_PATH_NOT_FOUND;
                }

                // 3. 检查保存路径是否存在（跨平台实现）
                try
                {
                    if (!Directory.Exists(saveFilePath))
                    {
                        if (log != null) log.LogError($"路径不存在: {saveFilePath}");
                        return (int)RobotError.ERR_SAVE_FILE_PATH_NOT_FOUND;
                    }
                }
                catch (Exception ex)
                {
                    if (log != null) log.LogError($"路径检查异常: {ex.Message}");
                    return (int)RobotError.ERR_SAVE_FILE_PATH_NOT_FOUND;
                }

                if (log != null) log.LogInfo($"路径验证通过: {saveFilePath}");

                // 4. 发起RPC调用

                int rtn = proxy.FileDownload(fileType, fileName);
                if (rtn != 0)
                {
                    if (rtn == -1)
                    {
                        if (log != null) log.LogError("文件不存在");
                        return (int)RobotError.ERR_POINTTABLE_NOTFOUND;
                    }
                    else
                    {
                        if (log != null) log.LogError($"文件下载请求失败，错误码: {rtn}");
                        return rtn;
                    }
                }

                // 5. 建立Socket连接
                Socket client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                client.ReceiveTimeout = 5000; // 15秒超时
                client.SendTimeout = 5000;

                try
                {
                    // 使用20011作为端口号
                    IAsyncResult connectResult = client.BeginConnect(robot_ip, DOWNLOAD_POINT_TABLE_PORT, null, null);
                    if (!connectResult.AsyncWaitHandle.WaitOne(5000)) // 5秒连接超时
                    {
                        client.Close();
                        if (log != null) log.LogError("连接服务器超时");
                        return (int)RobotError.ERR_SOCKET_COM_FAILED;
                    }
                    client.EndConnect(connectResult);
                }
                catch (Exception ex)
                {
                    client.Close();
                    if (log != null) log.LogError($"连接服务器失败: {ex.Message}");
                    return (int)RobotError.ERR_RPC_ERROR;
                }

                // 6. 接收文件数据
                byte[] totalBuffer = new byte[1024 * 1024 * 50]; // 50MB缓冲区
                int totalBytes = 0;
                string expectedMd5 = "";
                int expectedSize = 0;
                bool headerFound = false;
                bool sizeMd5Found = false;
                bool downloadSuccess = false;
                DateTime startTime = DateTime.Now;

                try
                {
                    while (true)
                    {
                        // 超时检查
                        if ((DateTime.Now - startTime).TotalMilliseconds > 15000) // 15秒超时
                        {
                            if (log != null) log.LogError("下载超时");
                            break;
                        }

                        byte[] buffer = new byte[8192]; // 8KB缓冲区
                        int received = client.Receive(buffer);
                        if (received < 1)
                        {
                            if (log != null) log.LogError("接收数据异常");
                            break;
                        }

                        // 追加到总缓冲区
                        Buffer.BlockCopy(buffer, 0, totalBuffer, totalBytes, received);
                        totalBytes += received;

                        // 检查文件头 (4字节)
                        if (!headerFound && totalBytes >= 4)
                        {
                            string header = Encoding.ASCII.GetString(totalBuffer, 0, 4);
                            if (header != "/f/b")
                            {
                                if (log != null) log.LogError($"无效文件头: {header}");
                                break;
                            }
                            headerFound = true;
                            if (log != null) log.LogInfo("找到文件头");
                        }

                        // 提取长度和MD5 (4字节头 + 10字节长度 + 32字节MD5 = 46字节)
                        if (headerFound && !sizeMd5Found && totalBytes >= 46)
                        {
                            string sizeStr = Encoding.ASCII.GetString(totalBuffer, 4, 10);
                            if (!int.TryParse(sizeStr, out expectedSize))
                            {
                                if (log != null) log.LogError($"无效长度格式: {sizeStr}");
                                break;
                            }

                            expectedMd5 = Encoding.ASCII.GetString(totalBuffer, 14, 32);
                            sizeMd5Found = true;

                            if (log != null)
                                log.LogInfo($"预期大小: {expectedSize}, MD5: {expectedMd5}");
                        }

                        // 检查是否接收完成
                        if (headerFound && sizeMd5Found && totalBytes == expectedSize)
                        {
                            downloadSuccess = true;
                            break;
                        }
                    }

                    if (!downloadSuccess)
                    {
                        if (log != null) log.LogError("文件下载未完成");
                        return (int)RobotError.ERR_DOWN_LOAD_FILE_FAILED;
                    }

                    // 7. 验证文件尾 (最后4字节)
                    //string footer = Encoding.ASCII.GetString(totalBuffer, totalBytes - 4, 4);
                    //if (footer != "/b/f")
                    //{
                    //    if (log != null) log.LogError($"无效文件尾: {footer}");
                    //}

                    // 8. 提取文件内容 (跳过46字节头，去掉4字节尾)
                    int contentLength = totalBytes - 46 - 4;
                    byte[] fileContent = new byte[contentLength];
                    Buffer.BlockCopy(totalBuffer, 46, fileContent, 0, contentLength);

                    // 9. 计算并校验MD5
                    string computedMd5;
                    using (MD5 md5 = MD5.Create())
                    {
                        byte[] hash = md5.ComputeHash(fileContent);
                        computedMd5 = BitConverter.ToString(hash).Replace("-", "").ToLower();
                    }

                    if (computedMd5 != expectedMd5.ToLower())
                    {
                        if (log != null)
                            log.LogError($"MD5校验失败，预期: {expectedMd5}, 实际: {computedMd5}");
                        return (int)RobotError.ERR_DOWN_LOAD_FILE_CHECK_FAILED;
                    }

                    // 10. 保存文件
                    string fullPath = Path.Combine(saveFilePath, fileName);
                    try
                    {
                        System.IO.File.WriteAllBytes(fullPath, fileContent);
                        if (log != null) log.LogInfo($"文件保存成功: {fullPath}");
                    }
                    catch (Exception ex)
                    {
                        if (log != null) log.LogError($"文件保存失败: {ex.Message}");
                        return (int)RobotError.ERR_DOWN_LOAD_FILE_WRITE_FAILED;
                    }

                    // 11. 发送成功响应
                    client.Send(Encoding.ASCII.GetBytes("SUCCESS"));
                    return 0;
                }
                finally
                {
                    client.Close();
                }
            }
            catch (SocketException sockEx)
            {
                if (log != null) log.LogError($"Socket异常: {sockEx.Message}");
                return g_sock_com_err;
            }
            catch (Exception ex)
            {
                if (log != null) log.LogError($"系统异常: {ex.Message}");
                return g_sock_com_err;
            }
        }

        /** 
        * @brief 上传文件 
        * @param [in] fileType 文件类型    0-lua文件
        * @param [in] filePath 文件路径    “D://test.lua”
        * @return 错误码 
        */
        private int FileUpLoad(int fileType, string filePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                //判断上传文件是否存在
                FileInfo fileInfo = new FileInfo(filePath);
                if (!fileInfo.Exists)
                {
                    if (log != null)
                    {
                        log.LogInfo("file not existed!");
                    }
                    return (int)RobotError.ERR_UPLOAD_FILE_NOT_FOUND;
                }

                int totalSize = GetFileSize(filePath) + 4 + 46;
                if (totalSize > MAX_UPLOAD_FILE_SIZE)
                {
                    if (log != null)
                    {
                        log.LogInfo("Files larger than 2 MB are not supported!");
                    }
                    return -1;
                }
                if (log != null)
                {
                    log.LogInfo($"all upload file size is {totalSize}");
                }
                string fileName = fileInfo.Name;
                int rtn = proxy.FileUpload(fileType, fileName);
                if (rtn != 0)
                {
                    return rtn;
                }

                IPAddress ipAddr = IPAddress.Parse(robot_ip);
                IPEndPoint ipEndPoint = new IPEndPoint(ipAddr, 20010);

                using (Socket client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                Thread.Sleep(40);
                IAsyncResult connResult = client.BeginConnect(ipEndPoint, null, null);
                connResult.AsyncWaitHandle.WaitOne(2000, true);  //等待2秒

                if (!connResult.IsCompleted)
                {
                    client.Close();
                    return (int)RobotError.ERR_OTHER;
                }
                if (log != null)
                {
                    log.LogDebug("Upload file connected!");
                }

                client.ReceiveTimeout = 100000;
                client.SendTimeout = 2000;

                string sendMd5 = getMD5ByMD5CryptoService(filePath).ToLower();
                if (log != null)
                {
                    log.LogDebug($"send Md5 is {sendMd5}!");
                }

                int num = client.Send(System.Text.Encoding.Default.GetBytes("/f/b" + totalSize.ToString("D10") + sendMd5));
                if (num < 1)
                {
                    if (log != null)
                    {
                        log.LogDebug("send head failed!");
                    }
                    return (int)RobotError.ERR_OTHER;
                }

                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                long leftLength = fs.Length;//还没有读取的文件内容长度
                byte[] buffer = new byte[2 * 1024 * 1024]; //创建接收文件内容的字节数组
                int maxLength = buffer.Length;//每次读取的最大字节数
                int readLength = 0;//每次实际返回的字节数长度      
                int fileStart = 0;//文件开始读取的位置
                while (leftLength > 0)
                {
                    fileUploadPercent = (totalSize - leftLength) * 1.0 / totalSize * 100;
                    Console.WriteLine($"robot file upload percent {fileUploadPercent}");
                    fs.Position = fileStart;//设置文件流的读取位置
                    if (leftLength < maxLength)
                    {
                        readLength = fs.Read(buffer, 0, Convert.ToInt32(leftLength));
                    }
                    else
                    {
                        readLength = fs.Read(buffer, 0, maxLength);
                    }
                    if (readLength == 0)
                    {
                        break;
                    }
                    fileStart += readLength;
                    leftLength -= readLength;
                    if (log != null)
                    {
                        log.LogDebug($"left length {leftLength}!");
                    }
                    num = client.Send(buffer, readLength, SocketFlags.None);
                    if (log != null)
                    {
                        log.LogDebug($"send {num}!");
                    }
                    if (num < 1)
                    {
                        if (log != null)
                        {
                            log.LogError("send file failed!");
                        }
                        return (int)RobotError.ERR_OTHER;
                    }
                }
                }   // end using(FileStream)
                // 记录发送开始时间
                DateTime sendStartTime = DateTime.Now;
                if (log != null)
                {
                    log.LogInfo($"send file start at: {sendStartTime:yyyy-MM-dd HH:mm:ss.fff}");
                }

                num = client.Send(System.Text.Encoding.Default.GetBytes("/b/f"));
                if (num < 1)
                {
                    if (log != null)
                    {
                        log.LogDebug("send end failed!");
                    }
                    return (int)RobotError.ERR_OTHER;
                }

                // 记录发送完成时间
                DateTime sendEndTime = DateTime.Now;
                if (log != null)
                {
                    log.LogInfo($"send file end success at: {sendEndTime:yyyy-MM-dd HH:mm:ss.fff}");
                    log.LogInfo($"send duration: {(sendEndTime - sendStartTime).TotalMilliseconds} ms");
                }

                byte[] resultBuf = new byte[1024]; // 最大50M

                // 记录接收开始时间
                DateTime receiveStartTime = DateTime.Now;
                Console.WriteLine("start recv");
                num = client.Receive(resultBuf);
                Console.WriteLine($" recv over {num}");
                // 记录接收完成时间
                DateTime receiveEndTime = DateTime.Now;

                // 计算总耗时（从发送开始到接收完成）
                TimeSpan totalDuration = receiveEndTime - sendStartTime;
                // 计算接收耗时
                TimeSpan receiveDuration = receiveEndTime - receiveStartTime;

                if (log != null)
                {
                    log.LogInfo($"receive completed at: {receiveEndTime:yyyy-MM-dd HH:mm:ss.fff}");
                    log.LogInfo($"total duration (send to receive): {totalDuration.TotalMilliseconds} ms");
                    log.LogInfo($"receive duration: {receiveDuration.TotalMilliseconds} ms");
                }
                //num = client.Send(System.Text.Encoding.Default.GetBytes("/b/f"));
                //if (num < 1)
                //{
                //    if (log != null)
                //    {
                //        log.LogDebug("send end failed!");
                //    }
                //    return (int)RobotError.ERR_OTHER;
                //}

                //if (log != null)
                //{
                //    log.LogDebug($"send file end success!");
                //}

                //byte[] resultBuf = new byte[1024];//最大50M
                //num = client.Receive(resultBuf);
                if (num < 1)
                {
                    if (log != null)
                    {
                        log.LogDebug("get result failed!");
                    }
                    return (int)RobotError.ERR_OTHER;
                }
                if (log != null)
                {
                    log.LogDebug($"recv success!");
                }
                if (Encoding.UTF8.GetString(resultBuf, 0, 7) == "SUCCESS")
                {
                    if (log != null)
                    {
                        log.LogInfo($"fileUpLoad({filePath}) : {"success"}");
                    }
                    fileUploadPercent = 100;
                    return (int)RobotError.ERR_SUCCESS;
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError("upload get result fail!");
                    }
                    if (log != null)
                    {
                        log.LogInfo($"fileUpLoad({filePath}) : {"fail"}");
                    }
                    return (int)RobotError.ERR_OTHER;
                }
                }   // end using(Socket)
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 删除文件 
        * @param [in] fileType 文件类型    0-lua文件
        * @param [in] fileName 文件名称    “test.lua”
        * @return 错误码 
        */
        private int FileDelete(int fileType, string fileName)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.FileDelete(fileType, fileName);
                if (log != null)
                {
                    log.LogInfo($"FileDelete({fileType},{fileName}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 上传Lua文件
        * @param [in] filePath 本地lua文件路径名 ".../test.lua"或".../test.tar.gz"
        * @param [out] errStr 错误信息
        * @return 错误码 
        */
        public int LuaUpload(string filePath, ref string errStr)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            FileInfo fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists)
            {
                return (int)RobotError.ERR_UPLOAD_FILE_NOT_FOUND;
            }

            int rtn = FileUpLoad(0, filePath);
            if (rtn == 0)
            {
                object[] result = proxy.LuaUpLoadUpdate(fileInfo.Name);

                errStr = (string)result[1];
                if ((int)result[0] != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"LuaUpLoadUpdate({errStr})");
                    }
                }

                if (log != null)
                {
                    log.LogInfo($"LuaUpLoadUpdate({filePath}, ref {errStr}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            else
            {
                errStr = "Lua Upload Fail";
                if (log != null)
                {
                    log.LogError($"LuaUpLoadUpdate({filePath}, ref {errStr}) : {rtn}");
                }
                return rtn;
            }
        }

        /** 
        * @brief 下载Lua文件
        * @param [in] fileName 要下载的lua文件名"test.lua"或"test.tar.gz"
        * @param [in] savePath 保存文件本地路径“D://Down/”
        * @return 错误码 
        */
        public int LuaDownLoad(string fileName, string savePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int rtn = 0;
            string[] nameStrs = fileName.Split('.');
            if (nameStrs.Length > 2 && nameStrs[1] == "tar" && nameStrs[2] == "gz")
            {

                rtn = proxy.LuaDownLoadPrepare(fileName);
                if (log != null)
                {
                    log.LogDebug($"LuaDownLoad({fileName} rtn {rtn})");
                }
                if (rtn != 0)
                {
                    return rtn;
                }
            }
            rtn = FileDownLoad(0, fileName, savePath);
            if (rtn == -1)
            {
                return (int)RobotError.ERR_LUAFILENITFOUND;
            }
            else
            {
                return rtn;
            }

        }

        /** 
        * @brief 删除Lua文件
        * @param [in] fileName 要删除的lua文件名"test.lua"
        * @return 错误码 
        */
        public int LuaDelete(string fileName)
        {
            int rtn = FileDelete(0, fileName);
            return rtn;
        }

        /** 
        * @brief 获取当前所有lua文件名称
        * @param [out] luaNames lua文件名列表
        * @return 错误码 
        */
        public int GetLuaList(ref List<string> luaNames)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                // Step 1: 获取 lua 文件总数
                object[] result = proxy.GetLuaListPrepare();
                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetLuaListPrepare fail: {errcode}");
                    }
                    return errcode;
                }

                int luaNum = (int)result[1];

                // Step 2: 逐个获取文件名
                for (int i = 0; i < luaNum; i++)
                {
                    object[] nameResult = proxy.GetLuaNameWithID(i);
                    errcode = (int)nameResult[0];
                    if (errcode == 0)
                    {
                        luaNames.Add((string)nameResult[1]);
                    }
                    else
                    {
                        if (log != null)
                        {
                            log.LogError($"Execute GetLuaNameWithID fail: {errcode}");
                        }
                        return errcode;
                    }
                }

                if (log != null)
                {
                    log.LogInfo($"GetLuaList: {luaNum} files");
                }
                return 0;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /** 
        * @brief 设置485扩展轴参数
        * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
        * @param [in] servoCompany 伺服驱动器厂商，1-戴纳泰克
        * @param [in] servoModel 伺服驱动器型号，1-FD100-750C
        * @param [in] servoSoftVersion 伺服驱动器软件版本，1-V1.0
        * @param [in] servoResolution 编码器分辨率
        * @param [in] axisMechTransRatio 机械传动比
        * @return 错误码 
        */
        public int AuxServoSetParam(int servoId, int servoCompany, int servoModel, int servoSoftVersion, int servoResolution, double axisMechTransRatio)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.AuxServoSetParam(servoId, servoCompany, servoModel, servoSoftVersion, servoResolution, axisMechTransRatio);
                if (log != null)
                {
                    log.LogInfo($"AuxServoSetParam({servoId},{servoCompany},{servoModel},{servoSoftVersion},{servoResolution},{axisMechTransRatio}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取485扩展轴配置参数
         * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
         * @param [out] servoCompany 伺服驱动器厂商，1-戴纳泰克
         * @param [out] servoModel 伺服驱动器型号，1-FD100-750C
         * @param [out] servoSoftVersion 伺服驱动器软件版本，1-V1.0
         * @param [out] servoResolution 编码器分辨率
         * @param [out] axisMechTransRatio 机械传动比
         * @return 错误码 
         */
        public int AuxServoGetParam(int servoId, ref int servoCompany, ref int servoModel, ref int servoSoftVersion, ref int servoResolution, ref double axisMechTransRatio)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.AuxServoGetParam(servoId);
                if ((int)result[0] == 0)
                {
                    servoCompany = (int)result[1];
                    servoModel = (int)result[2];
                    servoSoftVersion = (int)result[3];
                    servoResolution = (int)result[4];
                    axisMechTransRatio = (double)result[5];
                }
                if (log != null)
                {
                    log.LogInfo($"AuxServoGetParam(ref {servoId},ref {servoCompany},ref {servoModel},ref {servoSoftVersion},ref {servoResolution},ref {axisMechTransRatio}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 设置485扩展轴使能/去使能
         * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
         * @param [in] status 使能状态，0-去使能， 1-使能
         * @return 错误码 
         */
        public int AuxServoEnable(int servoId, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.AuxServoEnable(servoId, status);
                if (log != null)
                {
                    log.LogInfo($"AuxServoEnable({servoId},{status}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 设置485扩展轴控制模式
         * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
         * @param [in] mode 控制模式，0-位置模式，1-速度模式
         * @return 错误码 
         */
        public int AuxServoSetControlMode(int servoId, int mode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.AuxServoSetControlMode(servoId, mode);
                if (log != null)
                {
                    log.LogInfo($"AuxServoSetControlMode({servoId},{mode}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 设置485扩展轴目标位置(位置模式)
        * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
        * @param [in] pos 目标位置，mm或°
        * @param [in] speed 目标速度，mm/s或°/s
        * @param [in] acc 加速度百分比[0-100]
        * @return 错误码 
        */
        public int AuxServoSetTargetPos(int servoId, double pos, double speed, double acc = 100)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.AuxServoSetTargetPos(servoId, pos, speed, acc);
                if (log != null)
                {
                    log.LogInfo($"AuxServoSetTargetPos({servoId},{pos},{speed},{acc}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 设置485扩展轴目标速度(速度模式)
        * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
        * @param [in] speed 目标速度，mm/s或°/s
        * @param [in] acc 加速度百分比[0-100]
        * @return 错误码 
        */
        public int AuxServoSetTargetSpeed(int servoId, double speed, double acc = 100)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.AuxServoSetTargetSpeed(servoId, speed, acc);
                if (log != null)
                {
                    log.LogInfo($"AuxServoSetTargetSpeed({servoId},{speed}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 设置485扩展轴目标转矩(力矩模式)
        * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
        * @param [in] torque 目标力矩，Nm
        * @return 错误码 
        */
        public int AuxServoSetTargetTorque(int servoId, double torque)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.AuxServoSetTargetTorque(servoId, torque);
                if (log != null)
                {
                    log.LogInfo($"AuxServoSetTargetTorque({servoId},{torque}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 设置485扩展轴回零
        * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
        * @param [in] mode 回零模式，1-当前位置回零；2-负限位回零；3-正限位回零
        * @param [in] searchVel 回零速度，mm/s或°/s
        * @param [in] latchVel 箍位速度，mm/s或°/s
        * @param [in] acc 加速度百分比[0-100]
        * @return 错误码 
        */
        public int AuxServoHoming(int servoId, int mode, double searchVel, double latchVel, double acc = 100)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.AuxServoHoming(servoId, mode, searchVel, latchVel, acc);
                if (log != null)
                {
                    log.LogInfo($"AuxServoHoming({servoId},{mode},{searchVel},{latchVel},{acc}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 清除485扩展轴错误信息
        * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
        * @return 错误码 
        */
        public int AuxServoClearError(int servoId)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.AuxServoClearError(servoId);
                if (log != null)
                {
                    log.LogInfo($"AuxServoClearError({servoId}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取485扩展轴伺服状态
         * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
         * @param [out] servoErrCode 伺服驱动器故障码
         * @param [out] servoState 伺服驱动器状态 bit0:0-未使能；1-使能;  bit1:0-未运动；1-正在运动;  bit4 0-未定位完成；1-定位完成；  bit5：0-未回零；1-回零完成
         * @param [out] servoPos 伺服当前位置 mm或°
         * @param [out] servoSpeed 伺服当前速度 mm/s或°/s
         * @param [out] servoTorque 伺服当前转矩Nm
         * @return 错误码 
         */
        public int AuxServoGetStatus(int servoId, ref int servoErrCode, ref int servoState, ref double servoPos, ref double servoSpeed, ref double servoTorque)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.AuxServoGetStatus(servoId);
                if ((int)result[0] == 0)
                {
                    servoErrCode = (int)result[1];
                    servoState = (int)result[2];
                    servoPos = (double)result[3];
                    servoSpeed = (double)result[4];
                    servoTorque = (double)result[5];
                }
                if (log != null)
                {
                    log.LogInfo($"AuxServoGetStatus({servoId},ref {servoErrCode},ref {servoState},ref {servoPos},ref {servoSpeed},ref {servoTorque}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 设置状态反馈中485扩展轴数据轴号
         * @param [in] servoId 伺服驱动器ID，范围[1-16],对应从站ID 
         * @return 错误码 
         */
        public int AuxServosetStatusID(int servoId)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.AuxServosetStatusID(servoId);
                if (log != null)
                {
                    log.LogInfo($"AuxServosetStatusID({servoId}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取机器人实时状态结构体
         * @param [out] pkg 机器人实时状态结构体 
         * @return 错误码 
         */
        //public int GetRobotRealTimeState(ref ROBOT_STATE_PKG pkg)
        //{
        //    if (IsSockComError())
        //    {
        //        return g_sock_com_err;
        //    }

        //    try
        //    {
        //        pkg = robot_state_pkg;
        //        return 0;
        //    }
        //    catch
        //    {
        //        if (IsSockComError())
        //        {
        //            if (log != null)
        //            {
        //                log.LogError($"RPC exception");
        //            }
        //            return g_sock_com_err;

        //        }
        //        else
        //        {
        //            return (int)RobotError.ERR_SUCCESS;
        //        }
        //    }
        //}

        /** 
         * @brief 获取机器人外设协议
         * @param [out] protocol 机器人外设协议号 4096-扩展轴控制卡；4097-ModbusSlave；4098-ModbusMaster
         * @return 错误码 
         */
        public int GetExDevProtocol(ref int protocol)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetExDevProtocol();
                if ((int)result[0] == 0)
                {
                    protocol = (int)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetExDevProtocol(ref {protocol}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
         * @brief 获取机器人外设协议
         * @param [in] protocol 机器人外设协议号 4096-扩展轴控制卡；4097-ModbusSlave；4098-ModbusMaster
         * @return 错误码 
         */
        public int SetExDevProtocol(int protocol)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetExDevProtocol(protocol);
                if (log != null)
                {
                    log.LogInfo($"SetExDevProtocol({protocol}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置机器人加速度
         * @param [in] acc 机器人加速度百分比
         * @return 错误码
         */
        public int SetOaccScale(double acc)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetOaccScale(acc);
                if (log != null)
                {
                    log.LogInfo($"SetOaccScale({acc}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
	     * @brief 控制箱AO飞拍开始
	     * @param [in] AONum 控制箱AO编号
	     * @param [in] maxTCPSpeed 最大TCP速度值[1-5000mm/s]，默认1000
	     * @param [in] maxAOPercent 最大TCP速度值对应的AO百分比，默认100%
	     * @param [in] zeroZoneCmp 死区补偿值AO百分比，整形，默认为20%，范围[0-100]
	     * @return 错误码
	     */

        public int MoveAOStart(int AONum, int maxTCPSpeed, int maxAOPercent, int zeroZoneCmp)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.MoveAOStart(AONum, maxTCPSpeed, maxAOPercent, zeroZoneCmp);
                if (log != null)
                {
                    log.LogInfo($"MoveAOStart({AONum}, {maxTCPSpeed}, {maxAOPercent}, {zeroZoneCmp}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 控制箱AO飞拍停止
         * @return 错误码
         */
        public int MoveAOStop()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.MoveAOStop();
                if (log != null)
                {
                    log.LogInfo($"MoveAOStop() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 末端AO飞拍开始
         * @param [in] AONum 末端AO编号
         * @param [in] maxTCPSpeed 最大TCP速度值[1-5000mm/s]，默认1000
         * @param [in] maxAOPercent 最大TCP速度值对应的AO百分比，默认100%
         * @param [in] zeroZoneCmp 死区补偿值AO百分比，整形，默认为20%，范围[0-100]
         * @return 错误码
         */
        public int MoveToolAOStart(int AONum, int maxTCPSpeed, int maxAOPercent, int zeroZoneCmp)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.MoveToolAOStart(AONum, maxTCPSpeed, maxAOPercent, zeroZoneCmp);
                if (log != null)
                {
                    log.LogInfo($"MoveToolAOStart({AONum}, {maxTCPSpeed}, {maxAOPercent}, {zeroZoneCmp}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 末端AO飞拍停止
         * @return 错误码
         */
        public int MoveToolAOStop()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.MoveToolAOStop();
                if (log != null)
                {
                    log.LogInfo($"MoveToolAOStop() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 可移动装置停止运动
        * @return 错误码
        */
        public int TractorStop()
        {
            int rtn = ProgramStop();
            return rtn;
        }

        /**
         * @brief UDP扩展轴通讯参数配置
         * @param [in] ip PLC IP地址
         * @param [in] port	端口号
         * @param [in] period	通讯周期(ms，默认为2，请勿修改此参数)
         * @param [in] lossPkgTime	丢包检测时间(ms)
         * @param [in] lossPkgNum	丢包次数
         * @param [in] disconnectTime	通讯断开确认时长
         * @param [in] reconnectEnable	通讯断开自动重连使能 0-不使能 1-使能
         * @param [in] reconnectPeriod	重连周期间隔(ms)
         * @param [in] reconnectNum	重连次数
         * @param [in] selfConnect 断电重启是否自动建立连接；0-不建立连接；1-建立连接
         * @return 错误码
         */
        public int ExtDevSetUDPComParam(string ip, int port, int period, int lossPkgTime, int lossPkgNum, int disconnectTime, int reconnectEnable, int reconnectPeriod, int reconnectNum, int selfConnect)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ExtDevSetUDPComParam(ip, port, period, lossPkgTime, lossPkgNum, disconnectTime, reconnectEnable, reconnectPeriod, reconnectNum, selfConnect);
                if (log != null)
                {
                    log.LogInfo($"ExtDevSetUDPComParam({ip}, {port}, {period}, {lossPkgTime}, {lossPkgNum}, {disconnectTime}, {reconnectEnable}, {reconnectPeriod}, {reconnectNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取UDP扩展轴通讯参数
         * @param [out] ip PLC IP地址
         * @param [out] port	端口号
         * @param [out] period	通讯周期(ms，默认为2，请勿修改此参数)
         * @param [out] lossPkgTime	丢包检测时间(ms)
         * @param [out] lossPkgNum	丢包次数
         * @param [out] disconnectTime	通讯断开确认时长
         * @param [out] reconnectEnable	通讯断开自动重连使能 0-不使能 1-使能
         * @param [out] reconnectPeriod	重连周期间隔(ms)
         * @param [out] reconnectNum	重连次数
         * @param [out] selfConnect 重启控制箱后是否自动重连；0-不重连；1-重连
         * @return 错误码
         */
        public int ExtDevGetUDPComParam(ref string ip, ref int port, ref int period, ref int lossPkgTime, ref int lossPkgNum, ref int disconnectTime, ref int reconnectEnable, ref int reconnectPeriod, ref int reconnectNum, ref int selfConnect)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.ExtDevGetUDPComParam();
                if ((int)result[0] == 0)
                {
                    ip = (string)result[1];
                    port = (int)result[2];
                    period = (int)result[3];
                    lossPkgTime = (int)result[4];
                    lossPkgNum = (int)result[5];
                    disconnectTime = (int)result[6];
                    reconnectEnable = (int)result[7];
                    reconnectPeriod = (int)result[8];
                    reconnectNum = (int)result[9];
                    selfConnect = (int)(result[10]);

                }
                if (log != null)
                {
                    log.LogInfo($"ExtDevGetUDPComParam(ref {ip}, ref {port}, ref {period}, ref {lossPkgTime}, ref {lossPkgNum}, ref {disconnectTime}, ref {reconnectEnable}, ref {reconnectPeriod}, ref {reconnectNum},, ref {selfConnect}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 加载UDP通信
         * @return 错误码
         */
        public int ExtDevLoadUDPDriver()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ExtDevLoadUDPDriver();
                if (log != null)
                {
                    log.LogInfo($"ExtDevLoadUDPDriver() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 卸载UDP通信
         * @return 错误码
         */
        public int ExtDevUnloadUDPDriver()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ExtDevUnloadUDPDriver();
                if (log != null)
                {
                    log.LogInfo($"ExtDevUnloadUDPDriver() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief UDP扩展轴回零
         * @param [in] axisID 轴号[1-4]
         * @param [in] mode 回零方式 0-当前位置回零，1-负限位回零，2-正限位回零
         * @param [in] searchVel 寻零速度(mm/s)
         * @param [in] latchVel 寻零箍位速度(mm/s)
         * @return 错误码
         */
        public int ExtAxisSetHoming(int axisID, int mode, double searchVel, double latchVel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ExtAxisSetHoming(axisID, mode, searchVel, latchVel);
                Console.WriteLine("ExtAxisSetHoming rtnn is  " + rtn);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisSetHoming({axisID}, {mode}, {searchVel}, {latchVel}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError($"RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief UDP扩展轴点动开始
         * @param [in] axisID 轴号[1-4]
         * @param [in] direction 转动方向 0-反向；1-正向
         * @param [in] vel 速度(mm/s)
         * @param [in] acc (加速度 mm/s2)
         * @param [in] maxDistance 最大点动距离
         * @return 错误码
         */
        public int ExtAxisStartJog(int axisID, int direction, double vel, double acc, double maxDistance)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.ExtAxisStartJog(6, axisID, direction, vel, acc, maxDistance);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisStartJog({axisID}, {direction}, {vel}, {acc}, {maxDistance}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief UDP扩展轴点动停止
         * @param [in] axisID 轴号[1-4]
         * @return 错误码
         */
        public int ExtAxisStopJog(int axisID)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            while (is_sendcmd == true) //说明当前正在处理上一条指令
            {
                Thread.Sleep(10);
            }

            g_sendbuf = $"/f/bIII19III240III14IIIStopExtAxisJogIII/b/f";
            is_sendcmd = true;
            if (log != null)
            {
                log.LogInfo($"StopExtAxisJog() : {g_sock_com_err}");
            }
            return 0;
        }

        /**
         * @brief UDP扩展轴使能
         * @param [in] axisID 轴号[1-4]
         * @param [in] status 0-去使能；1-使能
         * @return 错误码
         */
        public int ExtAxisServoOn(int axisID, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ExtAxisServoOn(axisID, status);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisServoOn({axisID}, {status}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
            * @brief 可移动装置使能
            * @param enable false-去使能；true-使能
            * @return 错误码
            */
        public int TractorEnable(bool enable)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int enable1;
                if (enable == false)
                {
                    enable1 = 0;
                }
                else
                {
                    enable1 = 1;
                }

                int rtn = proxy.TractorEnable(enable1);
                if (log != null)
                {
                    log.LogInfo($"execute TractorEnable({enable}) : {rtn}");
                }
                return rtn;

            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }
        /**
        * @brief 可移动装置回零
        * @return 错误码
        */
        public int TractorHoming()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.TractorHoming();

                if (log != null)
                {
                    log.LogInfo($"execute TractorHoming : {rtn}");
                }
                return rtn;

            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 可移动装置直线运动
        * @param distance 直线运动距离（mm）
        * @param vel 直线运动速度百分比（0-100）
        * @return 错误码
        */
        public int TractorMoveL(double distance, double vel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.TractorMoveL(distance, vel);

                if (log != null)
                {
                    log.LogInfo($"execute TractorMoveL({distance}, {vel}) : {rtn}");
                }

                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 可移动装置圆弧运动
        * @param radio 圆弧运动半径（mm）
        * @param angle 圆弧运动角度（°）
        * @param vel 直线运动速度百分比（0-100）
        * @return 错误码
        */
        public int TractorMoveC(double radio, double angle, double vel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.TractorMoveC(radio, angle, vel);

                if (log != null)
                {
                    log.LogInfo($"execute TractorMoveC({radio}, {angle},{vel}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 设置焊丝寻位扩展IO端口
        * @param searchDoneDINum 焊丝寻位成功DO端口(0-127)
        * @param searchStartDONum 焊丝寻位启停控制DO端口(0-127)
        * @return 错误码
        */
        public int SetWireSearchExtDIONum(int searchDoneDINum, int searchStartDONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWireSearchExtDIONum(searchDoneDINum, searchStartDONum);

                if (log != null)
                {
                    log.LogInfo($"execute SetWireSearchExtDIONum({searchDoneDINum}, {searchStartDONum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 设置焊机控制模式扩展DO端口
        * @param DONum 焊机控制模式DO端口(0-127)
        * @return 错误码
        */
        public int SetWeldMachineCtrlModeExtDoNum(int DONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldMachineCtrlModeExtDoNum(DONum);

                if (log != null)
                {
                    log.LogInfo($"execute SetWeldMachineCtrlModeExtDoNum({DONum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief 设置焊机控制模式
         * @param [in] mode 焊机控制模式;0-直流一元模式；1-脉冲一元模式；2-JOB模式；3-近控模式；4-分别模式；5-CC/CV模式；6-TIG；7-CMT, 8-松下-有脉冲模式，9-松下-无脉冲模式
         * @param [in] ioType 控制类型；0-控制箱IO；1-数字通信协议(UDP);2-数字通信协议(ModbusTCP)
         * @return 错误码
         */
        public int SetWeldMachineCtrlMode(int mode,int ioType = 1)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] input = new object[2] { ioType, mode };
                int rtn = proxy.SetWeldMachineCtrlMode(input);

                if (log != null)
                {
                    log.LogInfo($"execute SetWeldMachineCtrlMode({mode}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取焊机控制模式
        * @param [out] mode 焊机控制模式;0-直流一元模式；1-脉冲一元模式；2-JOB模式；3-近控模式；4-分别模式；5-CC/CV模式；6-TIG；7-CMT
        * @return 错误码
        */
        public int GetWeldMachineCtrlMode(ref int mode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetWeldMachineCtrlMode();
                int errcode = (int)result[0];
                if (errcode == 0)
                {
                    mode = (int)result[1];
                }
                else
                {
                    log?.LogError($"execute GetWeldMachineCtrlMode fail {errcode}");
                }
                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief UDP扩展轴运动
        * @param [in] pos 目标位置
        * @param [in] ovl 速度百分比
        * @param [in] blend 平滑参数(mm或ms)
        * @return 错误码
        */
        public int ExtAxisMove(ExaxisPos pos, double ovl, double blend=-1)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                //单独调用时，默认异步运动
                int rtn = proxy.ExtAxisMoveJ(0, pos.ePos[0], pos.ePos[1], pos.ePos[2], pos.ePos[3], ovl, (float)blend);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisMoveJ({pos.ePos[0]}, {pos.ePos[1]}, {pos.ePos[2]}, {pos.ePos[3]}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置扩展DO
         * @param [in] DONum DO编号
         * @param [in] bOpen 开关 true-开；false-关
         * @param [in] smooth 是否平滑
         * @param [in] block 是否阻塞
         * @return 错误码
         */
        public int SetAuxDO(int DONum, bool bOpen, bool smooth, bool block)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int openFlag = bOpen ? 1 : 0;
                int smoothFlag = smooth ? 1 : 0;
                int noBlockFlag = block ? 0 : 1;

                int rtn = proxy.SetAuxDO(DONum, openFlag, smoothFlag, noBlockFlag);
                if (log != null)
                {
                    log.LogInfo($"SetAuxDO({DONum}, {openFlag}, {smoothFlag}, {noBlockFlag}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置扩展AO
         * @param [in] AONum AO编号 
         * @param [in] value 模拟量值[0-4095]
         * @param [in] block 是否阻塞
         * @return 错误码
         */
        public int SetAuxAO(int AONum, double value, bool block)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int noBlockFlag = block ? 0 : 1;

                int rtn = proxy.SetAuxAO(AONum, value, noBlockFlag);
                if (log != null)
                {
                    log.LogInfo($"SetAuxAO({AONum}, {value}, {block}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置扩展DI输入滤波时间
         * @param [in] filterTime 滤波时间(ms)
         * @return 错误码
         */
        public int SetAuxDIFilterTime(int filterTime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetAuxDIFilterTime(filterTime);
                if (log != null)
                {
                    log.LogInfo($"SetAuxDIFilterTime({filterTime}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置扩展AI输入滤波时间
         * @param [in] AONum AO编号
         * @param [in] filterTime 滤波时间(ms)
         * @return 错误码
         */
        public int SetAuxAIFilterTime(int AONum, int filterTime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetAuxAIFilterTime(AONum, filterTime);
                if (log != null)
                {
                    log.LogInfo($"SetAuxAIFilterTime({AONum},{filterTime}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待扩展DI输入
         * @param [in] DINum DI编号
         * @param [in] bOpen 开关 0-关；1-开
         * @param [in] time 最大等待时间(ms)
         * @param [in] errorAlarm 是否继续运动
         * @return 错误码
         */
        public int WaitAuxDI(int DINum, bool bOpen, int time, bool errorAlarm)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int openFlag = bOpen ? 1 : 0;
                int errorAlarmFlag = errorAlarm ? 1 : 0;

                int rtn = proxy.WaitAuxDI(DINum, openFlag, time, errorAlarmFlag);
                if (log != null)
                {
                    log.LogInfo($"WaitAuxDI({DINum}, {bOpen}, {time}, {errorAlarm}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待扩展AI输入
         * @param [in] AINum AI编号
         * @param [in] sign 0-大于；1-小于
         * @param [in] value AI值
         * @param [in] time 最大等待时间(ms)
         * @param [in] errorAlarm 是否继续运动
         * @return 错误码
         */
        public int WaitAuxAI(int AINum, int sign, int value, int time, bool errorAlarm)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int errorAlarmFlag = errorAlarm ? 1 : 0;

                int rtn = proxy.WaitAuxAI(AINum, sign, value, time, errorAlarmFlag);
                if (log != null)
                {
                    log.LogInfo($"WaitAuxAI({AINum}, {sign}, {value}, {time}, {errorAlarm}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取扩展DI值
         * @param [in] DINum DI编号
         * @param [in] isNoBlock 是否阻塞
         * @param [out] isOpen 0-关；1-开
         * @return 错误码
         */
        public int GetAuxDI(int DINum, bool isNoBlock, ref bool isOpen)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int blockFlag = isNoBlock ? 0 : 1;

                object[] result = proxy.GetAuxDI(DINum, blockFlag);
                if ((int)result[0] == 0)
                {
                    int openFlag = (int)result[1];
                    isOpen = (openFlag == 1) ? true : false;
                }
                if (log != null)
                {
                    log.LogInfo($"GetAuxDI({DINum}, {isNoBlock}, ref {isOpen}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取扩展AI值
         * @param [in] AINum AI编号
         * @param [in] isNoBlock 是否阻塞
         * @param [in] value 输入值
         * @return 错误码
         */
        public int GetAuxAI(int AINum, bool isNoBlock, ref int value)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int blockFlag = isNoBlock ? 0 : 1;
                object[] result = proxy.GetAuxAI(AINum, blockFlag);
                if ((int)result[0] == 0)
                {
                    value = (int)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAuxAI({AINum}, {isNoBlock}, ref {value}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief UDP扩展轴通信异常断开后恢复连接
         * @return 错误码
         */
        public int ExtDevUDPClientComReset()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ExtDevUDPClientComReset();
                if (log != null)
                {
                    log.LogInfo($"ExtDevUDPClientComReset() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief UDP扩展轴通信异常断开后关闭通讯
         * @return 错误码
         */
        public int ExtDevUDPClientComClose()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ExtDevUDPClientComClose();
                if (log != null)
                {
                    log.LogInfo($"ExtDevUDPClientComClose() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief UDP扩展轴参数配置
         * @param [in] axisID 轴号
         * @param [in] axisType 扩展轴类型 0-平移；1-旋转
         * @param [in] axisDirection 扩展轴方向 0-正向；1-方向 
         * @param [in] axisMax 扩展轴最大位置 mm
         * @param [in] axisMin 扩展轴最小位置 mm
         * @param [in] axisVel 速度mm/s
         * @param [in] axisAcc 加速度mm/s2
         * @param [in] axisLead 导程mm
         * @param [in] encResolution 编码器分辨率
         * @param [in] axisOffect焊缝起始点扩展轴偏移量
         * @param [in] axisCompany 驱动器厂家 1-禾川；2-汇川；3-松下
         * @param [in] axisModel 驱动器型号 1-禾川-SV-XD3EA040L-E，2-禾川-SV-X2EA150A-A，1-汇川-SV620PT5R4I，1-松下-MADLN15SG，2-松下-MSDLN25SG，3-松下-MCDLN35SG
         * @param [in] axisEncType 编码器类型  0-增量；1-绝对值
         * @return 错误码
         */
        public int ExtAxisParamConfig(int axisID, int axisType, int axisDirection, double axisMax, double axisMin, double axisVel, double axisAcc, double axisLead, int encResolution, double axisOffect, int axisCompany, int axisModel, int axisEncType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ExtAxisParamConfig(axisID, axisType, axisDirection, axisMax, axisMin, axisVel, axisAcc, axisLead, encResolution, axisOffect, axisCompany, axisModel, axisEncType);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisParamConfig({axisType}, {axisDirection}, {axisMax}, {axisMin}, {axisVel}, {axisAcc}, {axisLead}, {encResolution}, {axisOffect}, {axisCompany}, {axisModel}, {axisEncType}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief UDP扩展轴参数获取
        * @param [in] axisID 扩展轴号[1-4]
        * @param [out] axisType 扩展轴类型 0-平移；1-旋转
        * @param [out] axisDirection 扩展轴方向 0-正向；1-方向
        * @param [out] axisMax 扩展轴最大位置 mm
        * @param [out] axisMin 扩展轴最小位置 mm
        * @param [out] axisVel 速度mm/s
        * @param [out] axisAcc 加速度mm/s2
        * @param [out] axisLead 导程mm
        * @param [out] encResolution 编码器分辨率
        * @param [out] axisOffect焊缝起始点扩展轴偏移量
        * @param [out] axisCompany 驱动器厂家 1-禾川；2-汇川；3-松下
        * @param [out] axisModel 驱动器型号 1-禾川-SV-XD3EA040L-E，2-禾川-SV-X2EA150A-A，1-汇川-SV620PT5R4I，1-松下-MADLN15SG，2-松下-MSDLN25SG，3-松下-MCDLN35SG
        * @param [out] axisEncType 编码器类型  0-增量；1-绝对值
        * @return 错误码
        */
        public int ExtAxisGetParamConfig(int axisID, ref int axisType, ref int axisDirection, ref double axisMax, ref double axisMin, ref double axisVel, ref double axisAcc, ref double axisLead, ref int encResolution, ref double axisOffect, ref int axisCompany, ref int axisModel, ref int axisEncType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.ExtAxisGetParamConfig(axisID);
                if ((int)result[0] == 0)
                {
                    axisType = (int)(result[1]);
                    axisDirection = (int)(result[2]);
                    axisMax = (double)(result[3]);
                    axisMin = (double)(result[4]);
                    axisVel = (double)(result[5]);
                    axisAcc = (double)(result[6]);
                    axisLead = (double)(result[7]);
                    encResolution = (int)(result[8]);
                    axisOffect = (double)(result[9]);
                    axisCompany = (int)(result[10]);
                    axisModel = (int)(result[11]);
                    axisEncType = (int)(result[12]);
                }
                if (log != null)
                {
                    log.LogInfo($"ExtAxisGetParamConfig({axisID}, ref {axisType}, ref {axisDirection}, ref {axisMax},ref {axisMin}, ref {axisVel}, ref {axisAcc}, ref {axisLead}, ref {encResolution}, ref {axisOffect}, ref {axisCompany}, ref {axisModel}, ref {axisEncType}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取扩展轴驱动器配置信息
         * @param [in] axisId 轴号[1-4]
         * @param [out] axisCompany 驱动器厂家 1-禾川；2-汇川；3-松下
         * @param [out] axisModel 驱动器型号 1-禾川-SV-XD3EA040L-E，2-禾川-SV-X2EA150A-A，1-汇川-SV620PT5R4I，1-松下-MADLN15SG，2-松下-MSDLN25SG，3-松下-MCDLN35SG
         * @param [out] axisEncType 编码器类型  0-增量；1-绝对值
         * @return 错误码
         */
        private int GetExAxisDriverConfig(int axisId, ref int axisCompany, ref int axisModel, ref int axisEncType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetExAxisDriverConfig(axisId);
                if ((int)result[0] == 0)
                {
                    axisCompany = (int)result[1];
                    axisModel = (int)result[2];
                    axisEncType = (int)result[3];
                }
                if (log != null)
                {
                    log.LogInfo($"GetExAxisDriverConfig({axisId}, ref {axisCompany}, ref {axisModel}, ref {axisEncType}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置扩展轴安装位置
         * @param [in] installType 0-机器人安装在外部轴上，1-机器人安装在外部轴外
         * @return 错误码
         */
        public int SetRobotPosToAxis(int installType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetRobotPosToAxis(installType);
                if (log != null)
                {
                    log.LogInfo($"SetRobotPosToAxis({installType}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置扩展轴系统DH参数配置
         * @param [in]  axisConfig 外部轴构型，0-单自由度直线滑轨，1-两自由度L型变位机，2-三自由度，3-四自由度，4-单自由度变位机
         * @param [in]  axisDHd1 外部轴DH参数d1 mm
         * @param [in]  axisDHd2 外部轴DH参数d2 mm
         * @param [in]  axisDHd3 外部轴DH参数d3 mm
         * @param [in]  axisDHd4 外部轴DH参数d4 mm
         * @param [in]  axisDHa1 外部轴DH参数11 mm
         * @param [in]  axisDHa2 外部轴DH参数a2 mm
         * @param [in]  axisDHa3 外部轴DH参数a3 mm
         * @param [in]  axisDHa4 外部轴DH参数a4 mm
         * @return 错误码
         */
        public int SetAxisDHParaConfig(int axisConfig, double axisDHd1, double axisDHd2, double axisDHd3, double axisDHd4, double axisDHa1, double axisDHa2, double axisDHa3, double axisDHa4)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetAxisDHParaConfig(axisConfig, axisDHd1, axisDHd2, axisDHd3, axisDHd4, axisDHa1, axisDHa2, axisDHa3, axisDHa4);
                if (log != null)
                {
                    log.LogInfo($"SetAxisDHParaConfig({axisConfig}, {axisDHd1}, {axisDHd2}, {axisDHd3}, {axisDHd4}, {axisDHa1}, {axisDHa2}, {axisDHa3}, {axisDHa4}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置扩展轴坐标系参考点-四点法
         * @param [in]  pointNum 点编号[1-4]
         * @return 错误码
         */
        public int ExtAxisSetRefPoint(int pointNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ExtAxisSetRefPoint(pointNum);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisSetRefPoint({pointNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 计算扩展轴坐标系-四点法
         * @param [out]  coord 坐标系值
         * @return 错误码
         */
        public int ExtAxisComputeECoordSys(ref DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.ExtAxisComputeECoordSys();
                if ((int)result[0] == 0)
                {
                    coord.tran.x = (double)result[1];
                    coord.tran.y = (double)result[2];
                    coord.tran.z = (double)result[3];
                    coord.rpy.rx = (double)result[4];
                    coord.rpy.ry = (double)result[5];
                    coord.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ExtAxisComputeECoordSys({coord.tran.x}, ref {coord.tran.y}, ref {coord.tran.z}, ref {coord.rpy.rx}, ref {coord.rpy.ry}, ref {coord.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 应用扩展轴坐标系
         * @param [in]  applyAxisId 扩展轴编号 bit0-bit3对应扩展轴编号1-4，如应用扩展轴1和3，则是 0b 0000 0101；也就是5
         * @param [in]  axisCoordNum 扩展轴坐标系编号
         * @param [in]  coord 坐标系值
         * @param [in]  calibFlag 标定标志 0-否，1-是
         * @return 错误码
         */
        public int ExtAxisActiveECoordSys(int applyAxisId, int axisCoordNum, DescPose coord, int calibFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ExtAxisActiveECoordSys(applyAxisId, axisCoordNum, coord.tran.x, coord.tran.y, coord.tran.z, coord.rpy.rx, coord.rpy.ry, coord.rpy.rz, calibFlag);
                if (log != null)
                {
                    log.LogInfo($"ExtAxisActiveECoordSys({applyAxisId}, {axisCoordNum}, {coord.tran.x}, {coord.tran.y}, {coord.tran.z}, {coord.rpy.rx}, {coord.rpy.ry}, {coord.rpy.rz}, {calibFlag}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置标定参考点在变位机末端坐标系下位姿
         * @param [in] pos 位姿值
         * @return 错误码
         */
        public int SetRefPointInExAxisEnd(DescPose pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetRefPointInExAxisEnd(pos.tran.x, pos.tran.y, pos.tran.z, pos.rpy.rx, pos.rpy.ry, pos.rpy.rz);
                if (log != null)
                {
                    log.LogInfo($"SetRefPointInExAxisEnd({pos.tran.x}, {pos.tran.y}, {pos.tran.z}, {pos.rpy.rx}, {pos.rpy.ry}, {pos.rpy.rz}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 变位机坐标系参考点设置
         * @param [in]  pointNum 点编号[1-4]
         * @return 错误码
         */
        public int PositionorSetRefPoint(int pointNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PositionorSetRefPoint(pointNum);
                if (log != null)
                {
                    log.LogInfo($"PositionorSetRefPoint({pointNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 变位机坐标系计算-四点法
         * @param [out]  coord 坐标系值
         * @return 错误码
         */
        public int PositionorComputeECoordSys(ref DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.PositionorComputeECoordSys();
                if ((int)result[0] == 0)
                {
                    coord.tran.x = (double)result[1];
                    coord.tran.y = (double)result[2];
                    coord.tran.z = (double)result[3];
                    coord.rpy.rx = (double)result[4];
                    coord.rpy.ry = (double)result[5];
                    coord.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"PositionorComputeECoordSys({coord.tran.x}, ref {coord.tran.y}, ref {coord.tran.z}, ref {coord.rpy.rx}, ref {coord.rpy.ry}, ref {coord.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

       
        /**
       * @brief  UDP扩展轴与机器人直线运动同步运动
       * @param  [in] joint_pos  目标关节位置,单位deg
       * @param  [in] desc_pos   目标笛卡尔位姿
       * @param  [in] tool  工具坐标号，范围[0~14]
       * @param  [in] user  工件坐标号，范围[0~14]
       * @param  [in] vel  速度百分比，范围[0~100]
       * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
       * @param  [in] ovl  速度缩放因子，范围[0~100]
       * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm	 
       * @param  [in] epos  扩展轴位置，单位mm
       * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
       * @param  [in] offset_pos  位姿偏移量
       * @return  错误码
       */
        public int ExtAxisSyncMoveL(JointPos joint_pos, DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendR, ExaxisPos epos, int offset_flag, DescPose offset_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int search = 0;
                int rtn = -1;
                double[] joint = joint_pos.jPos;
                double[] desc = new double[6] { desc_pos.tran.x, desc_pos.tran.y, desc_pos.tran.z, desc_pos.rpy.rx, desc_pos.rpy.ry, desc_pos.rpy.rz };
                double[] offect = new double[6] { offset_pos.tran.x, offset_pos.tran.y, offset_pos.tran.z, offset_pos.rpy.rx, offset_pos.rpy.ry, offset_pos.rpy.rz };

                rtn = proxy.ExtAxisMoveJ(1, epos.ePos[0], epos.ePos[1], epos.ePos[2], epos.ePos[3], ovl, blendR);
                if (rtn != 0)
                {
                    if (log != null)
                    {
                        log.LogInfo($"ExtAxisMoveJ( {epos.ePos[0]},{epos.ePos[1]},{epos.ePos[2]},{epos.ePos[3]},{offset_flag},{offect[0]},{offect[1]},{offect[2]},{offect[3]},{offect[4]},{offect[5]}) : {rtn}");
                    }
                    return rtn;
                }
               MoveL(joint_pos, desc_pos, tool, user, vel, acc, ovl, blendR, 0, epos,search, offset_flag, offset_pos, ovl,0);
                if (log != null)
                {
                    log.LogInfo($"MoveL({joint[0]},{joint[1]},{joint[2]},{joint[3]},{joint[4]},{joint[5]},{desc[0]},{desc[1]},{desc[2]},{desc[3]},{desc[4]},{desc[5]},{tool},{user},{vel},{acc},{ovl},{blendR}" +
                        $"{epos.ePos[0]},{epos.ePos[1]},{epos.ePos[2]},{epos.ePos[3]},{offset_flag},{offect[0]},{offect[1]},{offect[2]},{offect[3]},{offect[4]},{offect[5]}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  UDP扩展轴与机器人圆弧运动同步运动
         * @param  [in] joint_pos_p  路径点关节位置,单位deg
         * @param  [in] desc_pos_p   路径点笛卡尔位姿
         * @param  [in] ptool  工具坐标号，范围[0~14]
         * @param  [in] puser  工件坐标号，范围[0~14]
         * @param  [in] pvel  速度百分比，范围[0~100]
         * @param  [in] pacc  加速度百分比，范围[0~100],暂不开放
         * @param  [in] epos_p  中间点扩展轴位置，单位mm
         * @param  [in] poffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
         * @param  [in] offset_pos_p  位姿偏移量
         * @param  [in] joint_pos_t  目标点关节位置,单位deg
         * @param  [in] desc_pos_t   目标点笛卡尔位姿
         * @param  [in] ttool  工具坐标号，范围[0~14]
         * @param  [in] tuser  工件坐标号，范围[0~14]
         * @param  [in] tvel  速度百分比，范围[0~100]
         * @param  [in] tacc  加速度百分比，范围[0~100],暂不开放
         * @param  [in] epos_t  扩展轴位置，单位mm
         * @param  [in] toffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
         * @param  [in] offset_pos_t  位姿偏移量	 
         * @param  [in] ovl  速度缩放因子，范围[0~100]
         * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm	 
         * @return  错误码
         */
        public int ExtAxisSyncMoveC(JointPos joint_pos_p, DescPose desc_pos_p, int ptool, int puser, float pvel, float pacc, ExaxisPos epos_p, int poffset_flag, DescPose offset_pos_p, JointPos joint_pos_t, DescPose desc_pos_t, int ttool, int tuser, float tvel, float tacc, ExaxisPos epos_t, int toffset_flag, DescPose offset_pos_t, float ovl, float blendR)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = 0;
                double[] jointP = joint_pos_p.jPos;
                double[] descP = new double[6] { desc_pos_p.tran.x, desc_pos_p.tran.y, desc_pos_p.tran.z, desc_pos_p.rpy.rx, desc_pos_p.rpy.ry, desc_pos_p.rpy.rz };
                double[] offectP = new double[6] { offset_pos_p.tran.x, offset_pos_p.tran.y, offset_pos_p.tran.z, offset_pos_p.rpy.rx, offset_pos_p.rpy.ry, offset_pos_p.rpy.rz };
                double[] controlP = new double[4] { ptool, puser, pvel, pacc };

                double[] jointT = joint_pos_t.jPos;
                double[] descT = new double[6] { desc_pos_t.tran.x, desc_pos_t.tran.y, desc_pos_t.tran.z, desc_pos_t.rpy.rx, desc_pos_t.rpy.ry, desc_pos_t.rpy.rz };
                double[] offectT = new double[6] { offset_pos_t.tran.x, offset_pos_t.tran.y, offset_pos_t.tran.z, offset_pos_t.rpy.rx, offset_pos_t.rpy.ry, offset_pos_t.rpy.rz };
                double[] controlT = new double[4] { ttool, tuser, tvel, tacc };

                rtn = proxy.ExtAxisMoveJ(1, epos_t.ePos[0], epos_t.ePos[1], epos_t.ePos[2], epos_t.ePos[3], ovl, blendR);
                if (rtn != 0)
                {
                    if (log != null)
                    {
                        log.LogInfo($"ExtAxisMoveJ({epos_t.ePos[0]},{epos_t.ePos[1]},{epos_t.ePos[2]},{epos_t.ePos[3]},{blendR} : {rtn}");
                    }
                    return rtn;
                }

                MoveC(joint_pos_p, desc_pos_p, ptool, puser, pvel, pacc, epos_p, poffset_flag, offset_pos_p, joint_pos_t, desc_pos_t, ttool, tuser, tvel, tacc, epos_t, toffset_flag, offset_pos_t, ovl, blendR, ovl, 0);
                if (log != null)
                {
                    log.LogInfo($"MoveC({jointP[0]},{jointP[1]},{jointP[2]},{jointP[3]},{jointP[4]},{jointP[5]},{descP[0]},{descP[1]},{descP[2]},{descP[3]},{descP[4]},{descP[5]},{ptool},{puser},{pvel},{pacc}," +
                        $",{poffset_flag},{offectP[0]},{offectP[1]},{offectP[2]},{offectP[3]},{offectP[4]},{offectP[5]},) " +
                        $"{jointT[0]},{jointT[1]},{jointT[2]},{jointT[3]},{jointT[4]},{jointT[5]},{descT[0]},{descT[1]},{descT[2]},{descT[3]},{descT[4]},{descT[5]},{ttool},{tuser},{tvel},{tacc}," +
                        $"{toffset_flag},{offectT[0]},{offectT[1]},{offectT[2]},{offectT[3]},{offectT[4]},{offectT[5]},{ovl},{epos_t.ePos[0]},{epos_t.ePos[1]},{epos_t.ePos[2]},{epos_t.ePos[3]},{blendR} : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

     

       

        /**
         * @brief  焊丝寻位开始
         * @param  [in] refPos  1-基准点 2-接触点
         * @param  [in] searchVel   寻位速度 %
         * @param  [in] searchDis  寻位距离 mm
         * @param  [in] autoBackFlag 自动返回标志，0-不自动；-自动
         * @param  [in] autoBackVel  自动返回速度 %
         * @param  [in] autoBackDis  自动返回距离 mm
         * @param  [in] offectFlag  1-带偏移量寻位；2-示教点寻位
         * @return  错误码
         */
        public int WireSearchStart(int refPos, double searchVel, int searchDis, int autoBackFlag, double autoBackVel, int autoBackDis, int offectFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            //try
            //{
            int rtn = proxy.WireSearchStart(refPos, searchVel, searchDis, autoBackFlag, autoBackVel, autoBackDis, offectFlag);
            if (log != null)
            {
                log.LogInfo($"WireSearchStart({refPos}, {searchVel}, {searchDis}, {autoBackFlag}, {autoBackVel}, {autoBackDis}, {offectFlag}) : {rtn}");
            }
            return rtn;
            //}
            //catch
            //{
            //    if (log != null)
            //    {
            //        log.LogError($"RPC exception");
            //    }
            //    return (int)RobotError.ERR_RPC_ERROR;
            //}
        }

        /**
         * @brief  焊丝寻位结束
         * @param  [in] refPos  1-基准点 2-接触点
         * @param  [in] searchVel   寻位速度 %
         * @param  [in] searchDis  寻位距离 mm
         * @param  [in] autoBackFlag 自动返回标志，0-不自动；-自动
         * @param  [in] autoBackVel  自动返回速度 %
         * @param  [in] autoBackDis  自动返回距离 mm
         * @param  [in] offectFlag  1-带偏移量寻位；2-示教点寻位
         * @return  错误码
         */
        public int WireSearchEnd(int refPos, double searchVel, int searchDis, int autoBackFlag, double autoBackVel, int autoBackDis, int offectFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WireSearchEnd(refPos, searchVel, searchDis, autoBackFlag, autoBackVel, autoBackDis, offectFlag);
                if (log != null)
                {
                    log.LogInfo($"WireSearchEnd({refPos}, {searchVel}, {searchDis}, {autoBackFlag}, {autoBackVel}, {autoBackDis}, {offectFlag}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  计算焊丝寻位偏移量
         * @param  [in] seamType  焊缝类型
         * @param  [in] method   计算方法
         * @param  [in] varNameRef 基准点1-6，“#”表示无点变量
         * @param  [in] varNameRes 接触点1-6，“#”表示无点变量
         * @param  [out] offectFlag 0-偏移量直接叠加到指令点；1-偏移量需要对指令点进行坐标变换
         * @param  [out] offect 偏移位姿[x, y, z, a, b, c]
         * @return  错误码
         */
        public int GetWireSearchOffset(int seamType, int method, string[] varNameRef, string[] varNameRes, ref int offsetFlag, ref DescPose offset)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetWireSearchOffset(seamType, method, varNameRef[0], varNameRef[1], varNameRef[2], varNameRef[3], varNameRef[4], varNameRef[5], varNameRes[0], varNameRes[1], varNameRes[2], varNameRes[3], varNameRes[4], varNameRes[5]);
                if ((int)result[0] == 0)
                {
                    offsetFlag = (int)result[1];
                    offset.tran.x = (double)result[2];
                    offset.tran.y = (double)result[3];
                    offset.tran.z = (double)result[4];
                    offset.rpy.rx = (double)result[5];
                    offset.rpy.ry = (double)result[6];
                    offset.rpy.rz = (double)result[7];
                }
                if (log != null)
                {
                    log.LogInfo($"GetWireSearchOffect({seamType}, {method}, {varNameRef[0]}, {varNameRef[1]}, {varNameRef[2]}, {varNameRef[3]}, {varNameRef[4]}, {varNameRef[5]}, {varNameRes[0]}, {varNameRes[1]}, {varNameRes[2]}, {varNameRes[3]}, {varNameRes[4]}, {varNameRes[5]}, {offsetFlag}, {offset.tran.x}, ref {offset.tran.y}, ref {offset.tran.z}, ref {offset.rpy.rx}, ref {offset.rpy.ry}, ref {offset.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  等待焊丝寻位完成
         * @return  错误码
         */
        public int WireSearchWait(string name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WireSearchWait(name);
                if (log != null)
                {
                    log.LogInfo($"WireSearchWait() : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  焊丝寻位接触点写入数据库
         * @param  [in] varName  接触点名称 “RES0” ~ “RES99”
         * @param  [in] pos  接触点数据[x, y, x, a, b, c]
         * @return  错误码
         */
        public int SetPointToDatabase(string varName, DescPose pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                double[] tmpPos = new double[6] { pos.tran.x, pos.tran.y, pos.tran.z, pos.rpy.rx, pos.rpy.ry, pos.rpy.rz };
                int rtn = proxy.SetPointToDatabase(varName, tmpPos);
                if (log != null)
                {
                    log.LogInfo($"SetPointToDatabase({varName}, {pos.tran.x}, {pos.tran.y}, {pos.tran.z}, {pos.rpy.rx}, {pos.rpy.ry}, {pos.rpy.rz}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  电弧跟踪控制
         * @param  [in] flag 开关，0-关；1-开
         * @param  [in] dalayTime 滞后时间，单位ms
         * @param  [in] isLeftRight 左右偏差补偿
         * @param  [in] klr 左右调节系数(灵敏度)
         * @param  [in] tStartLr 左右开始补偿时间cyc
         * @param  [in] stepMaxLr 左右每次最大补偿量 mm
         * @param  [in] sumMaxLr 左右总计最大补偿量 mm
         * @param  [in] isUpLow 上下偏差补偿
         * @param  [in] kud 上下调节系数(灵敏度)
         * @param  [in] tStartUd 上下开始补偿时间cyc
         * @param  [in] stepMaxUd 上下每次最大补偿量 mm
         * @param  [in] sumMaxUd 上下总计最大补偿量
         * @param  [in] axisSelect 上下坐标系选择，0-摆动；1-工具；2-基座
         * @param  [in] referenceType 上下基准电流设定方式，0-反馈；1-常数
         * @param  [in] referSampleStartUd 上下基准电流采样开始计数(反馈)，cyc
         * @param  [in] referSampleCountUd 上下基准电流采样循环计数(反馈)，cyc
         * @param  [in] referenceCurrent 上下基准电流mA
         * @param  [in] offsetType 偏置跟踪类型，0-不偏置；1-采样；2-百分比  /version 3.7.9
         * @param  [in] offsetParameter 偏置参数；采样(偏置采样开始时间，默认采一周期)；百分比(偏置百分比(-100 ~ 100)) /version 3.7.9
         * @return  错误码
         */
        public int ArcWeldTraceControl(int flag, double delaytime, int isLeftRight, double klr, double tStartLr, double stepMaxLr, double sumMaxLr, int isUpLow, double kud, double tStartUd, double stepMaxUd, double sumMaxUd, int axisSelect, int referenceType, double referSampleStartUd, double referSampleCountUd, double referenceCurrent, int offsetType=0, int offsetParameter=0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                double[] paramLR = new double[4] { klr, tStartLr, stepMaxLr, sumMaxLr };
                double[] paramUD = new double[4] { kud, tStartUd, stepMaxUd, sumMaxUd };
                int rtn = proxy.ArcWeldTraceControl(flag, delaytime, isLeftRight, paramLR, isUpLow, paramUD, axisSelect, referenceType, referSampleStartUd, referSampleCountUd, referenceCurrent, offsetType, offsetParameter);
                if (log != null)
                {
                    log.LogInfo($"ArcWeldTraceControl({flag}, {delaytime}, {isLeftRight}, {klr}, {tStartLr}, {stepMaxLr}, {sumMaxLr}, {isUpLow}, {kud}, {tStartUd}, {stepMaxUd}, {sumMaxUd}, {axisSelect}, {referenceType}, {referSampleStartUd}, {referSampleCountUd}, {referenceCurrent},{offsetType}, {offsetParameter}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  电弧跟踪AI通带选择
         * @param  [in] channel 电弧跟踪AI通带选择,[0-3]
         * @return  错误码
         */
        public int ArcWeldTraceExtAIChannelConfig(int channel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ArcWeldTraceExtAIChannelConfig(channel);
                if (log != null)
                {
                    log.LogInfo($"ArcWeldTraceExtAIChannelConfig({channel} ) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief  力传感器辅助拖动
        * @param  [in] status 控制状态，0-关闭；1-开启
        * @param  [in] asaptiveFlag 自适应开启标志，0-关闭；1-开启
        * @param  [in] interfereDragFlag 干涉区拖动标志，0-关闭；1-开启
        * @param  [in] ingularityConstraintsFlag 奇异点策略，0-规避；1-穿越
        * @param  [in] M 惯性系数
        * @param  [in] B 阻尼系数
        * @param  [in] K 刚度系数
        * @param  [in] F 拖动六维力阈值
        * @param  [in] Fmax 最大拖动力限制 Nm
        * @param  [in] Vmax 最大关节速度限制 °/s
        * @return  错误码
        */
        public int EndForceDragControl(int status, int asaptiveFlag, int interfereDragFlag, int ingularityConstraintsFlag, double[] M, double[] B, double[] K, double[] F, double Fmax, double Vmax)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.EndForceDragControl(status, asaptiveFlag, interfereDragFlag, ingularityConstraintsFlag,1 , M, B, K, F, Fmax, Vmax);
                if (log != null)
                {
                    log.LogInfo($"EndForceDragControl({status}, {asaptiveFlag}, {interfereDragFlag},{ingularityConstraintsFlag}, {M}, {B}, {K}, {F}, {Fmax}, {Vmax}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  报错清除后力传感器自动开启
         * @param  [in] status 控制状态，0-关闭；1-开启
         * @return  错误码
         */
        public int SetForceSensorDragAutoFlag(int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetForceSensorDragAutoFlag(status);
                if (log != null)
                {
                    log.LogInfo($"SetForceSensorDragAutoFlag({status}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置六维力和关节阻抗混合拖动开关及参数
         * @param  [in] status 控制状态，0-关闭；1-开启
         * @param  [in] impedanceFlag 阻抗开启标志，0-关闭；1-开启
         * @param  [in] lamdeDain 拖动增益
         * @param  [in] KGain 刚度增益
         * @param  [in] BGain 阻尼增益
         * @param  [in] dragMaxTcpVel 拖动末端最大线速度限制
         * @param  [in] dragMaxTcpOriVel 拖动末端最大角速度限制
         * @return  错误码
         */
        public int ForceAndJointImpedanceStartStop(int status, int impedanceFlag, double[] lamdeDain, double[] KGain, double[] BGain, double dragMaxTcpVel, double dragMaxTcpOriVel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ForceAndJointImpedanceStartStop(status, impedanceFlag, lamdeDain, KGain, BGain, dragMaxTcpVel, dragMaxTcpOriVel);
                if (log != null)
                {
                    log.LogInfo($"ForceAndJointImpedanceStartStop({status}, {impedanceFlag}, {lamdeDain}, {KGain}, {BGain}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取力传感器拖动开关状态
         * @param  [out] dragState 力传感器辅助拖动控制状态，0-关闭；1-开启
         * @param  [out] sixDimensionalDragState 六维力辅助拖动控制状态，0-关闭；1-开启
         * @return  错误码
         */
        public int GetForceAndTorqueDragState(ref int dragState, ref int sixDimensionalDragState)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetForceAndTorqueDragState();
                if ((int)result[0] == 0)
                {
                    dragState = (int)result[1];
                    sixDimensionalDragState = (int)result[2];
                }
                if (log != null)
                {
                    log.LogInfo($"GetForceAndTorqueDragState(ref {dragState}, ref {sixDimensionalDragState}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置力传感器下负载重量
         * @param  [in] weight 负载重量 kg
         * @return  错误码
         */
        public int SetForceSensorPayLoad(double weight)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetForceSensorPayload(weight);
                if (log != null)
                {
                    log.LogInfo($"SetForceSensorPayLoad({weight}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置力传感器下负载质心
         * @param  [in] x 负载质心x mm 
         * @param  [in] y 负载质心y mm
         * @param  [in] z 负载质心z mm
         * @return  错误码
         */
        public int SetForceSensorPayLoadCog(double x, double y, double z)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetForceSensorPayloadCog(x, y, z);
                if (log != null)
                {
                    log.LogInfo($"SetForceSensorPayLoadCog({x}, {y}, {z}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取力传感器下负载重量
         * @param  [in] weight 负载重量 kg
         * @return  错误码
         */
        public int GetForceSensorPayLoad(ref double weight)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetForceSensorPayload();
                if ((int)result[0] == 0)
                {
                    weight = (double)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetForceSensorPayLoad(ref {weight}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取力传感器下负载质心
         * @param  [out] x 负载质心x mm 
         * @param  [out] y 负载质心y mm
         * @param  [out] z 负载质心z mm
         * @return  错误码
         */
        public int GetForceSensorPayLoadCog(ref double x, ref double y, ref double z)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetForceSensorPayloadCog();
                if ((int)result[0] == 0)
                {
                    x = (double)result[1];
                    y = (double)result[2];
                    z = (double)result[3];
                }
                if (log != null)
                {
                    log.LogInfo($"GetForceSensorPayLoadCog(ref {x}, ref {y}, ref {z}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  力传感器自动校零
         * @param  [out] weight 传感器质量 kg 
         * @param  [out] pos 传感器质心 mm
         * @return  错误码
         */
        public int ForceSensorAutoComputeLoad(ref double weight, ref DescTran pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            JointPos startJ = new JointPos(0, 0, 0, 0, 0, 0);
            DescPose startDesc = new DescPose(0, 0, 0, 0, 0, 0);
            GetActualJointPosDegree(1, ref startJ);
            GetActualTCPPose(1, ref startDesc);

            JointPos tmpJPos = new JointPos(0, 0, 0, 0, 0, 0);
            DescPose tmpDescPos = new DescPose(0, 0, 0, 0, 0, 0);
            DescPose offectPos = new DescPose(0, 0, 0, 0, 0, 0);
            ExaxisPos tmpExaxisPos = new ExaxisPos(0, 0, 0, 0);

            ForceSensorSetSaveDataFlag(1);

            GetActualJointPosDegree(1, ref tmpJPos);
            if (tmpJPos.jPos[2] < 0)
            {
                tmpJPos.jPos[3] += 90;
                GetForwardKin(tmpJPos, ref tmpDescPos);
            }
            else
            {
                tmpJPos.jPos[3] -= 90;
                GetForwardKin(tmpJPos, ref tmpDescPos);
            }
            MoveJ(tmpJPos, tmpDescPos, 0, 0, 100, 100, 100, tmpExaxisPos, -1, 0, offectPos);

            ForceSensorSetSaveDataFlag(2);

            GetActualJointPosDegree(1, ref tmpJPos);
            if (tmpJPos.jPos[5] < 0)
            {
                tmpJPos.jPos[5] += 90;
                GetForwardKin(tmpJPos, ref tmpDescPos);
            }
            else
            {
                tmpJPos.jPos[5] -= 90;
                GetForwardKin(tmpJPos, ref tmpDescPos);
            }
            MoveJ(tmpJPos, tmpDescPos, 0, 0, 100, 100, 100, tmpExaxisPos, -1, 0, offectPos);

            ForceSensorSetSaveDataFlag(3);

            ForceSensorComputeLoad(ref weight, ref pos);
            WaitMs(100);
            MoveJ(startJ, startDesc, 0, 0, 100, 100, 100, tmpExaxisPos, -1, 0, offectPos);
            return 0;
        }

        /**
         * @brief  传感器自动校零数据记录
         * @param  [in] recordCount 记录数据个数 1-3
         * @return  错误码
         */
        public int ForceSensorSetSaveDataFlag(int recordCount)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ForceSensorSetSaveDataFlag(recordCount);
                if (log != null)
                {
                    log.LogInfo($"ForceSensorSetSaveDataFlag({recordCount}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  传感器自动校零计算
         * @param  [out] weight 传感器质量 kg
         * @param  [out] pos 传感器质心 [x, y, z]
         * @return  错误码
         */
        public int ForceSensorComputeLoad(ref double weight, ref DescTran pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.ForceSensorComputeLoad();
                if ((int)result[0] == 0)
                {
                    weight = (double)result[1];
                    pos.x = (double)result[2];
                    pos.y = (double)result[3];
                    pos.z = (double)result[4];
                }
                if (log != null)
                {
                    log.LogInfo($"ForceSensorComputeLoad(ref {weight}, ref {pos.x}, ref {pos.y}, ref {pos.z}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  段焊获取位置和姿态
         * @param  [in] startPos 起始点坐标
         * @param  [in] endPos 终止点坐标
         * @param  [in] startDistance 焊接点至起点的长度
         * @param  [out] weldPointDesc 焊接点的笛卡尔坐标信息
         * @param  [out] weldPointJoint 焊接点的关节坐标信息
         * @param  [out] tool 工具号
         * @param  [out] user 工件号
         * @return  错误码
         */
        public int GetSegmentWeldPoint(DescPose startPos, DescPose endPos, double startDistance, ref DescPose weldPointDesc, ref JointPos weldPointJoint, ref int tool, ref int user)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                //log.LogInfo($"segment input param {startPos.tran.x} {startPos.tran.y} {startPos.tran.z} {startPos.rpy.rx}");
                double[] tmpStartDesc = new double[6] { startPos.tran.x, startPos.tran.y, startPos.tran.z, startPos.rpy.rx, startPos.rpy.ry, startPos.rpy.rz };
                double[] tmpEndDesc = new double[6] { endPos.tran.x, endPos.tran.y, endPos.tran.z, endPos.rpy.rx, endPos.rpy.ry, endPos.rpy.rz };
                object[] result = proxy.GetSegmentWeldPoint(tmpStartDesc, tmpEndDesc, startDistance);
                if ((int)result[0] == 0)
                {
                    string paramStr = (string)result[1];
                    //Console.WriteLine(paramStr);
                    string[] parS = paramStr.Split(',');
                    if (parS.Length != 14)
                    {
                        log.LogError("get segment weld point fail");
                        return -1;
                    }
                    weldPointJoint.jPos[0] = double.Parse(parS[0]);
                    weldPointJoint.jPos[1] = double.Parse(parS[1]);
                    weldPointJoint.jPos[2] = double.Parse(parS[2]);
                    weldPointJoint.jPos[3] = double.Parse(parS[3]);
                    weldPointJoint.jPos[4] = double.Parse(parS[4]);
                    weldPointJoint.jPos[5] = double.Parse(parS[5]);

                    weldPointDesc.tran.x = double.Parse(parS[6]);
                    weldPointDesc.tran.y = double.Parse(parS[7]);
                    weldPointDesc.tran.z = double.Parse(parS[8]);
                    weldPointDesc.rpy.rx = double.Parse(parS[9]);
                    weldPointDesc.rpy.ry = double.Parse(parS[10]);
                    weldPointDesc.rpy.rz = double.Parse(parS[11]);

                    tool = (int)double.Parse(parS[12]);
                    user = (int)double.Parse(parS[13]);
                    return (int)result[0];
                }
                if (log != null)
                {
                    log.LogInfo($"GetSegmentWeldPoint({startPos}, ref {endPos}, {startDistance}, ref {weldPointDesc}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置焊接工艺曲线参数
         * @param  [in] id 焊接工艺编号(1-99)
         * @param  [in] startCurrent 起弧电流(A)
         * @param  [in] startVoltage 起弧电压(V)
         * @param  [in] startTime 起弧时间(ms)
         * @param  [in] weldCurrent 焊接电流(A)
         * @param  [in] weldVoltage 焊接电压(V)
         * @param  [in] endCurrent 收弧电流(A)
         * @param  [in] endVoltage 收弧电压(V)
         * @param  [in] endTime 收弧时间(ms)
         * @return  错误码
         */
        public int WeldingSetProcessParam(int id, double startCurrent, double startVoltage, double startTime, double weldCurrent, double weldVoltage, double endCurrent, double endVoltage, double endTime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WeldingSetProcessParam(id, startCurrent, startVoltage, startTime, weldCurrent, weldVoltage, endCurrent, endVoltage, endTime);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetProcessParam({id}, {startCurrent}, {startVoltage}, {startTime}, {weldCurrent}, {weldVoltage}, {endCurrent}, {endVoltage}, {endTime}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取焊接工艺曲线参数
         * @param  [in] id 焊接工艺编号(1-99)
         * @param  [out] startCurrent 起弧电流(A)
         * @param  [out] startVoltage 起弧电压(V)
         * @param  [out] startTime 起弧时间(ms)
         * @param  [out] weldCurrent 焊接电流(A)
         * @param  [out] weldVoltage 焊接电压(V)
         * @param  [out] endCurrent 收弧电流(A)
         * @param  [out] endVoltage 收弧电压(V)
         * @param  [out] endTime 收弧时间(ms)
         * @return  错误码
         */
        public int WeldingGetProcessParam(int id, ref double startCurrent, ref double startVoltage, ref double startTime, ref double weldCurrent, ref double weldVoltage, ref double endCurrent, ref double endVoltage, ref double endTime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.WeldingGetProcessParam(id);
                if ((int)result[0] == 0)
                {
                    startCurrent = (double)result[1];
                    startVoltage = (double)result[2];
                    startTime = (double)result[3];
                    weldCurrent = (double)result[4];
                    weldVoltage = (double)result[5];
                    endCurrent = (double)result[6];
                    endVoltage = (double)result[7];
                    endTime = (double)result[8];
                }
                if (log != null)
                {
                    log.LogInfo($"WeldingGetProcessParam({id}, ref {startCurrent}, ref {startVoltage}, ref {startTime}, ref {weldCurrent}, ref {weldVoltage}, ref {endCurrent}, ref {endVoltage}, ref {endTime}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  末端传感器配置
         * @param  [in] idCompany 厂商，18-JUNKONG；25-HUIDE
         * @param  [in] idDevice 类型，0-JUNKONG/RYR6T.V1.0
         * @param  [in] idSoftware 软件版本，0-J1.0/HuiDe1.0(暂未开放)
         * @param  [in] idBus 挂载位置，1-末端1号口；2-末端2号口...8-末端8号口(暂未开放)
         * @return  错误码
         */
        public int AxleSensorConfig(int idCompany, int idDevice, int idSoftware, int idBus)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.AxleSensorConfig(idCompany, idDevice, idSoftware, idBus);
                if (log != null)
                {
                    log.LogInfo($"AxleSensorConfig({idCompany}, {idDevice}, {idSoftware}, {idBus}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取末端传感器配置
         * @param  [out] idCompany 厂商，18-JUNKONG；25-HUIDE
         * @param  [out] idDevice 类型，0-JUNKONG/RYR6T.V1.0
         * @return  错误码
         */
        public int AxleSensorConfigGet(ref int idCompany, ref int idDevice)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.AxleSensorConfigGet();
                if ((int)result[0] == 0)
                {
                    idCompany = (int)result[1];
                    idDevice = (int)result[2];
                }
                if (log != null)
                {
                    log.LogInfo($"AxleSensorConfigGet(ref {idCompany}, ref {idDevice}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  末端传感器激活
         * @param  [in] actFlag 0-复位；1-激活
         * @return  错误码
         */
        public int AxleSensorActivate(int actFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.AxleSensorActivate(actFlag);
                if (log != null)
                {
                    log.LogInfo($"AxleSensorActivate({actFlag}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  末端传感器寄存器写入
         * @param  [in] devAddr  设备地址编号 0-255
         * @param  [in] regHAddr 寄存器地址高8位
         * @param  [in] regLAddr 寄存器地址低8位
         * @param  [in] regNum  寄存器个数 0-255
         * @param  [in] data1 写入寄存器数值1
         * @param  [in] data2 写入寄存器数值2
         * @param  [in] isNoBlock 0-阻塞；1-非阻塞
         * @return  错误码
         */
        public int AxleSensorRegWrite(int devAddr, int regHAddr, int regLAddr, int regNum, int data1, int data2, int isNoBlock)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.AxleSensorRegWrite(devAddr, regHAddr, regLAddr, regNum, data1, data2, isNoBlock);
                if (log != null)
                {
                    log.LogInfo($"AxleSensorRegWrite({devAddr}, {regHAddr}, {regLAddr}, {regNum}, {data1}, {data2}, {isNoBlock}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
  * @brief  设置控制箱DO停止/暂停后输出是否复位
  * @param  [in] resetFlag  0-不复位；1-复位
  * @param  [in] reloadFlag 暂停恢复后是否重加载，0-不加载；1-加载
  * @return  错误码
  */
        public int SetOutputResetCtlBoxDO(int resetFlag, int reloadFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetOutputResetCtlBoxDO(resetFlag, reloadFlag);
                if (log != null)
                {
                    log.LogInfo($"SetOutputResetCtlBoxDO({resetFlag}, {reloadFlag}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置控制箱AO停止/暂停后输出是否复位
         * @param  [in] resetFlag  0-不复位；1-复位
         * @param  [in] reloadFlag 暂停恢复后是否重加载，0-不加载；1-加载
         * @return  错误码
         */
        public int SetOutputResetCtlBoxAO(int resetFlag, int reloadFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetOutputResetCtlBoxAO(resetFlag, reloadFlag);
                if (log != null)
                {
                    log.LogInfo($"SetOutputResetCtlBoxAO({resetFlag}, {reloadFlag}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置末端工具DO停止/暂停后输出是否复位
         * @param  [in] resetFlag  0-不复位；1-复位
         * @param  [in] reloadFlag 暂停恢复后是否重加载，0-不加载；1-加载
         * @return  错误码
         */
        public int SetOutputResetAxleDO(int resetFlag, int reloadFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetOutputResetAxleDO(resetFlag, reloadFlag);
                if (log != null)
                {
                    log.LogInfo($"SetOutputResetAxleDO({resetFlag}, {reloadFlag}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置末端工具AO停止/暂停后输出是否复位
         * @param  [in] resetFlag  0-不复位；1-复位
         * @param  [in] reloadFlag 暂停恢复后是否重加载，0-不加载；1-加载
         * @return  错误码
         */
        public int SetOutputResetAxleAO(int resetFlag, int reloadFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetOutputResetAxleAO(resetFlag, reloadFlag);
                if (log != null)
                {
                    log.LogInfo($"SetOutputResetAxleAO({resetFlag}, {reloadFlag}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置扩展DO停止/暂停后输出是否复位
         * @param  [in] resetFlag  0-不复位；1-复位
         * @param  [in] reloadFlag 暂停恢复后是否重加载，0-不加载；1-加载
         * @return  错误码
         */
        public int SetOutputResetExtDO(int resetFlag, int reloadFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetOutputResetExtDO(resetFlag, reloadFlag);
                if (log != null)
                {
                    log.LogInfo($"SetOutputResetExtDO({resetFlag}, {reloadFlag}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置扩展AO停止/暂停后输出是否复位
         * @param  [in] resetFlag  0-不复位；1-复位
         * @param  [in] reloadFlag 暂停恢复后是否重加载，0-不加载；1-加载
         * @return  错误码
         */
        public int SetOutputResetExtAO(int resetFlag, int reloadFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetOutputResetExtAO(resetFlag, reloadFlag);
                if (log != null)
                {
                    log.LogInfo($"SetOutputResetExtAO({resetFlag}, {reloadFlag}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  设置SmartTool停止/暂停后输出是否复位
         * @param  [in] resetFlag  0-不复位；1-复位
         * @param  [in] reloadFlag 暂停恢复后是否重加载，0-不加载；1-加载
         * @return  错误码
         */
        public int SetOutputResetSmartToolDO(int resetFlag, int reloadFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetOutputResetSmartToolDO(resetFlag, reloadFlag);
                if (log != null)
                {
                    log.LogInfo($"SetOutputResetSmartToolDO({resetFlag}, {reloadFlag}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  仿真摆动开始
         * @param  [in] weaveNum  摆动参数编号
         * @return  错误码
         */
        public int WeaveStartSim(int weaveNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WeaveStartSim(weaveNum);
                if (log != null)
                {
                    log.LogInfo($"WeaveStartSim({weaveNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  仿真摆动结束
         * @param  [in] weaveNum  摆动参数编号
         * @return  错误码
         */
        public int WeaveEndSim(int weaveNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WeaveEndSim(weaveNum);
                if (log != null)
                {
                    log.LogInfo($"WeaveEndSim({weaveNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  开始轨迹检测预警(不运动)
         * @param  [in] weaveNum   摆动参数编号
         * @return  错误码
         */
        public int WeaveInspectStart(int weaveNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WeaveInspectStart(weaveNum);
                if (log != null)
                {
                    log.LogInfo($"WeaveInspectStart({weaveNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 结束轨迹检测预警(不运动)
         * @param  [in] weaveNum   摆动参数编号
         * @return  错误码
         */
        public int WeaveInspectEnd(int weaveNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WeaveInspectEnd(weaveNum);
                if (log != null)
                {
                    log.LogInfo($"WeaveInspectEnd({weaveNum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 扩展IO-配置焊机气体检测信号
         * @param  [in] DONum  气体检测信号扩展DO编号
         * @return  错误码
         */
        public int SetAirControlExtDoNum(int DONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetAirControlExtDoNum(DONum);
                if (log != null)
                {
                    log.LogInfo($"SetAirControlExtDoNum({DONum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 扩展IO-配置焊机起弧信号
         * @param  [in] DONum  焊机起弧信号扩展DO编号
         * @return  错误码
         */
        public int SetArcStartExtDoNum(int DONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetArcStartExtDoNum(DONum);
                if (log != null)
                {
                    log.LogInfo($"SetArcStartExtDoNum({DONum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 扩展IO-配置焊机反向送丝信号
         * @param  [in] DONum  反向送丝信号扩展DO编号
         * @return  错误码
         */
        public int SetWireReverseFeedExtDoNum(int DONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWireReverseFeedExtDoNum(DONum);
                if (log != null)
                {
                    log.LogInfo($"SetWireReverseFeedExtDoNum({DONum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 扩展IO-配置焊机正向送丝信号
         * @param  [in] DONum  正向送丝信号扩展DO编号
         * @return  错误码
         */
        public int SetWireForwardFeedExtDoNum(int DONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWireForwardFeedExtDoNum(DONum);
                if (log != null)
                {
                    log.LogInfo($"SetWireForwardFeedExtDoNum({DONum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 扩展IO-配置焊机起弧成功信号
         * @param  [in] DINum  起弧成功信号扩展DI编号
         * @return  错误码
         */
        public int SetArcDoneExtDiNum(int DINum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetArcDoneExtDiNum(DINum);
                if (log != null)
                {
                    log.LogInfo($"SetArcDoneExtDINum({DINum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 扩展IO-配置焊机准备信号
         * @param  [in] DINum  焊机准备信号扩展DI编号
         * @return  错误码
         */
        public int SetWeldReadyExtDiNum(int DINum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldReadyExtDiNum(DINum);
                if (log != null)
                {
                    log.LogInfo($"SetWeldReadyExtDiNum({DINum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 扩展IO-配置焊接中断恢复信号
         * @param  [in] reWeldDINum  焊接中断后恢复焊接信号扩展DI编号
         * @param  [in] abortWeldDINum  焊接中断后退出焊接信号扩展DI编号
         * @return  错误码
         */
        public int SetExtDIWeldBreakOffRecover(int reWeldDINum, int abortWeldDINum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetExtDIWeldBreakOffRecover(reWeldDINum, abortWeldDINum);
                if (log != null)
                {
                    log.LogInfo($"SetExtDIWeldBreakOffRecover({reWeldDINum},{abortWeldDINum}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取扩展DI功能配置
        * @param [out] DIConfig 扩展DI输入配置；[0]-焊机准备；[1]-起弧成功；[2]-焊接中断恢复；[3]-焊接中断退出；[4]-焊丝寻位成功；[5]-激光焊机运行状态；[6]-激光焊机故障状态；[7-15]-预留
        * @return  错误码
        */
        public int GetExtDIConfig(ref int[] DIConfig)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetExtDIConfig();
                int errcode = (int)result[0];
                if (errcode == 0)
                {
                    for (int i = 0; i < 16; i++)
                    {
                        DIConfig[i] = (int)result[i + 1];
                    }
                }
                else
                {
                    log?.LogError($"execute GetExtDIConfig fail {errcode}");
                }
                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取扩展DO功能配置
        * @param [out] DOConfig 扩展DO输入配置；[0]-焊机起弧；[1]-气体检测；[2]-正向送丝；[3]-反向送丝；[4]-焊丝寻位；[5]-焊机控制模式；[6]-激光焊机使能；[7]-激光焊机启动；[8]-激光焊机复位；[9-15]-预留
        * @return  错误码
        */
        public int GetExtDOConfig(ref int[] DOConfig)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetExtDOConfig();
                int errcode = (int)result[0];
                if (errcode == 0)
                {
                    for (int i = 0; i < 16; i++)
                    {
                        DOConfig[i] = (int)result[i + 1];
                    }
                }
                else
                {
                    log?.LogError($"execute GetExtDOConfig fail {errcode}");
                }
                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置机器人碰撞检测方法
         * @param  [in] method 碰撞检测方法：0-电流模式；1-双编码器；2-电流和双编码器同时开启
         * @param [in] thresholdMode 碰撞等级阈值方式；0-碰撞等级固定阈值方式；1-自定义碰撞检测阈值
         * @return  错误码
         */
        public int SetCollisionDetectionMethod(int method,int thresholdMode=0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetCollisionDetectionMethod(method, thresholdMode);
                if (log != null)
                {
                    log.LogInfo($"SetCollisionDetectionMethod({method}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置静态下碰撞检测开始关闭
         * @param  [in] status 0-关闭；1-开启
         * @return  错误码
         */
        public int SetStaticCollisionOnOff(int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = 0;
                proxy.SetStaticCollisionOnOff(status);
                if (log != null)
                {
                    log.LogInfo($"SetStaticCollisionOnOff({status}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 关节扭矩功率检测
         * @param  [in] status 0-关闭；1-开启
         * @param  [in] power 设定最大功率(W)
         * @return  错误码
         */
        public int SetPowerLimit(int status, double power)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetPowerLimit(status, power);
                if (log != null)
                {
                    log.LogInfo($"SetPowerLimit({status},{power}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;

                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 关节扭矩控制开始
         * @return  错误码
         */
        //public int ServoJTStart()
        //{
        //    if (IsSockComError())
        //    {
        //        return g_sock_com_err;
        //    }
        //    try
        //    {
        //        int rtn = proxy.ServoJTStart();
        //        if (log != null)
        //        {
        //            log.LogInfo($"ServoJTStart() : {rtn}");
        //        }
        //        return rtn;
        //    }
        //    catch
        //    {
        //        if (IsSockComError())
        //        {
        //            if (log != null)
        //            {
        //                log.LogError($"RPC exception");
        //            }
        //            return g_sock_com_err;

        //        }
        //        else
        //        {
        //            return (int)RobotError.ERR_SUCCESS;
        //        }
        //    }
        //}


        /**
        * @brief 伺服运动开始，配合ServoJ、ServoCart指令使用
        * @param[in] comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
        * @param[in] filtertime 滤波时间，单位ms，默认0
        * @param[in] gain位置环增益数组，长度应为6，依次对应J1~J6关节位置环增益；传null时使用默认值{ -1.0, -1.0, -1.0, -1.0, -1.0, -1.0 }
        * @return  错误码
        */
        public int ServoMoveStart(int comType = 0, int filtertime = 0, double[] gain = null )
        {
            // 未传 gain 时给默认值
            if (gain == null)
            {
                gain = new double[6] { -1.0, -1.0, -1.0, -1.0, -1.0, -1.0 };
            }

            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    int rtn = proxy.ServoMoveStart(filtertime, gain[0], gain[1], gain[2], gain[3], gain[4], gain[5]);
                    log?.LogInfo($"ServoMoveStart() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    string cmdStr = "ServoMoveStart()";
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,            // 帧计数自增
                        cmdID = 689,                    // 命令ID固定为689
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoMoveStart UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoMoveStart invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 关节扭矩控制
         * @param [in] torque j1~j6关节扭矩，单位Nm
         * @param [in] interval 指令周期，单位s，范围[0.001~0.008]
         * @param [in] checkFlag 检测策略 0-不限制；1-限制功率；2-限制速度；3-功率和速度同时限制
         * @param [in] jPowerLimit 关节最大功率限制(W)
         * @param [in] jVelLimit 关节最大速度(°/s)
         * @return 错误码
         */
        public int ServoJT(double[] torque, double interval)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int checkFlag = 0;
                double[] jPowerLimit = { 0.0, 0.0, 0.0, 0.0, 0.0, 0.0 };
                double[] jVelLimit = { 0.0, 0.0, 0.0, 0.0, 0.0, 0.0 };
                int rtn = proxy.ServoJT(torque, interval, checkFlag, jPowerLimit, jVelLimit);
                if (log != null)
                {
                    log.LogInfo($"ServoJT() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        private string FormatDoubleArray(double[] arr, int decimalPlaces)
        {
            if (arr == null || arr.Length == 0)
                return "{}";

            StringBuilder sb = new StringBuilder();
            sb.Append("{");
            for (int i = 0; i < arr.Length; i++)
            {
                if (i > 0)
                    sb.Append(",");
                sb.Append(arr[i].ToString("F" + decimalPlaces));
            }
            sb.Append("}");
            return sb.ToString();
        }

        /**
        * @brief 关节扭矩控制
        * @param [in] torque j1~j6关节扭矩，单位Nm
        * @param [in] interval 指令周期，单位s，范围[0.001~0.008]
        * @param [in] checkFlag 检测策略 0-不限制；1-限制功率；2-限制速度；3-功率和速度同时限制
        * @param [in] jPowerLimit 关节最大功率限制(W)
        * @param [in] jVelLimit 关节最大速度(°/s)
        * @param [in]  comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
        * @return 错误码
        */
        public int ServoJT(double[] torque, double interval, int checkFlag, double[] jPowerLimit, double[] jVelLimit, int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                if (comType == 0)
                {
                    // XML-RPC 方式
                    int rtn = proxy.ServoJT(torque, interval, checkFlag, jPowerLimit, jVelLimit);
                    log?.LogInfo($"ServoJT() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    // UDP 方式
                    // 格式化数组为字符串，保留3位小数
                    string torqueStr = FormatDoubleArray(torque, 3);
                    string jPowerLimitStr = FormatDoubleArray(jPowerLimit, 3);
                    string jVelLimitStr = FormatDoubleArray(jVelLimit, 3);

                    // 构建命令字符串
                    string cmdStr = $"ServoJT({torqueStr},{interval:F3},{checkFlag},{jPowerLimitStr},{jVelLimitStr})";

                    // 构造帧
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,            // 帧计数自增
                        cmdID = 1200,                   // 命令ID固定为1200
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };

                    string frameStr = FrameHandle.PackFrame(frame);

                    // 通过UDP客户端发送
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoJT UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }

                    // UDP发送成功即返回0（不等待响应）
                    return 0;
                }
                else
                {
                    // 不支持的通信类型
                    log?.LogError($"ServoJT invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 伺服运动结束
        * @param[in] comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
        * @return  错误码
        */
        public int ServoMoveEnd(int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    int rtn = proxy.ServoMoveEnd();
                    log?.LogInfo($"ServoMoveEnd() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    string cmdStr = "ServoMoveEnd()";
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 690,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoMoveEnd UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoMoveEnd invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置机器人 20004 端口反馈周期
         * @param [in] period 机器人 20004 端口反馈周期(ms)
         * @return  错误码
         */
        public int SetRobotRealtimeStateSamplePeriod(int period)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetRobotRealtimeStateSamplePeriod(period);
                if (log != null)
                {
                    log.LogInfo($"SetRobotRealtimeStateSamplePeriod({period}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  获取机器人 20004 端口反馈周期
         * @param [out] period 机器人 20004 端口反馈周期(ms)
         * @return 错误码
         */
        public int GetRobotRealtimeStateSamplePeriod(ref int period)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetRobotRealtimeStateSamplePeriod();
                if ((int)result[0] == 0)
                {
                    period = (int)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetRobotRealtimeStateSamplePeriod(ref {period}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
     * @brief 获取机器人关节驱动器温度(℃)
     * @return 错误码
     */
        public int GetJointDriverTemperature(double[] temperature)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                ROBOT_STATE_PKG pkg = new ROBOT_STATE_PKG();
                GetRobotRealTimeState(ref pkg);
                for (int i = 0; i < 6; i++)
                {
                    temperature[i] = pkg.jointDriverTemperature[i];
                }
                return g_sock_com_err;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"get joint driver temperature failed");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取机器人关节驱动器扭矩(Nm)
         * @return 错误码
         */
        public int GetJointDriverTorque(double[] torque)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                ROBOT_STATE_PKG pkg = new ROBOT_STATE_PKG();
                GetRobotRealTimeState(ref pkg);
                for (int i = 0; i < 6; i++)
                {
                    torque[i] = pkg.jointDriverTorque[i];
                }
                return g_sock_com_err;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"get joint driver torque failed");
                    }
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 电弧追踪 + 多层多道补偿开启
         * @return 错误码
         */
        public int ArcWeldTraceReplayStart()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ArcWeldTraceReplayStart();
                if (log != null)
                {
                    log.LogInfo($"ArcWeldTraceReplayStart() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 电弧追踪 + 多层多道补偿关闭
         * @return 错误码
         */
        public int ArcWeldTraceReplayEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.ArcWeldTraceReplayEnd();
                if (log != null)
                {
                    log.LogInfo($"ArcWeldTraceReplayEnd() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 偏移量坐标变化-多层多道焊
        * @param [in] pointO 基准点笛卡尔位姿
        * @param [in] pointX 基准点X向偏移方向点笛卡尔位姿
        * @param [in] pointZ 基准点Z向偏移方向点笛卡尔位姿
        * @param [in] dx x方向偏移量(mm)
        * @param [in] z方向偏移量(mm)
        * @param [in] 绕y轴偏移量(°)
        * @param [out] 计算结果偏移量
        * @return 错误码
        */
        public int MultilayerOffsetTrsfToBase(DescTran pointO, DescTran pointX, DescTran pointZ, double dx, double dy, double db, ref DescPose offset)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.MultilayerOffsetTrsfToBase(pointO.x, pointO.y, pointO.z, pointX.x, pointX.y, pointX.z, pointZ.x, pointZ.y, pointZ.z, dx, dy, db);
                if ((int)result[0] == 0)
                {
                    offset.tran.x = (double)result[1];
                    offset.tran.y = (double)result[2];
                    offset.tran.z = (double)result[3];
                    offset.rpy.rx = (double)result[4];
                    offset.rpy.ry = (double)result[5];
                    offset.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"MultilayerOffsetTrsfToBase({pointO.x}, {pointO.y}, {pointO.z}, {pointX.x}, {pointX.y}, {pointX.z}, {pointZ.x}, {pointZ.y}, {pointZ.z}, {dx}, {dy}, {db}): " + (int)result[0]);
                    log.LogInfo($"MultilayerOffsetTrsfToBase result offset ({offset.tran.x}, {offset.tran.y}, {offset.tran.z}, {offset.rpy.rx}, {offset.rpy.ry}, {offset.rpy.rz}): " + (int)result[0]);
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 指定姿态速度开启
         * @param [in] ratio 姿态速度百分比[0-300]
         * @return  错误码
         */
        public int AngularSpeedStart(int ratio)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.AngularSpeedStart(ratio);
                if (log != null)
                {
                    log.LogInfo($"AngularSpeedStart({ratio}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 指定姿态速度关闭
         * @return  错误码
         */
        public int AngularSpeedEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.AngularSpeedEnd();
                if (log != null)
                {
                    log.LogInfo($"AngularSpeedEnd() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 机器人软件升级
        * @param [in] filePath 软件升级包全路径
        * @param [in] block 是否阻塞至升级完成 true:阻塞；false:非阻塞
        * @return  错误码
        */
        public int SoftwareUpgrade(string filePath, bool block)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            int errcode = FileUpLoad(1, filePath);
            Console.WriteLine($"errcode is {errcode}");
            if (0 == errcode)
            {
                int result = proxy.SoftwareUpgrade();

                if (result != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"SoftwareUpgrade fail");
                    }
                    return result;
                }

                if (block)
                {
                    int upgradeState = -1;
                    Thread.Sleep(500);
                    GetSoftwareUpgradeState(ref upgradeState);
                    if (upgradeState == 0)
                    {
                        return -1;
                    }
                    while (upgradeState > 0 && upgradeState < 100)
                    {
                        Thread.Sleep(500);
                        GetSoftwareUpgradeState(ref upgradeState);
                    }

                    if (upgradeState == 100)
                    {
                        errcode = 0;
                    }
                    else
                    {
                        errcode = upgradeState;
                    }
                }
                return errcode;
            }
            else
            {
                return errcode;
            }
        }



        /**
        * @brief  获取机器人软件升级状态
        * @param [out] state 机器人软件包升级状态  0-空闲中或上传升级包中；1~100：升级完成百分比；-1:升级软件失败；-2：校验失败；-3：版本校验失败；-4：解压失败；-5：用户配置升级失败；-6：外设配置升级失败；-7：扩展轴配置升级失败；-8：机器人配置升级失败；-9：DH参数配置升级失败
        * @return  错误码
        */
        public int GetSoftwareUpgradeState(ref int state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            state = robot_state_pkg.softwareUpgradeState;

            return g_sock_com_err;
        }

        /**
         * @brief 设置485扩展轴运动加减速度
         * @param [in] acc 485扩展轴运动加速度
         * @param [in] dec 485扩展轴运动减速度
         * @return  错误码
         */
        public int AuxServoSetAcc(double acc, double dec)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.AuxServoSetAcc(acc, dec);
                if (log != null)
                {
                    log.LogInfo($"AuxServoSetAcc({acc}, {dec}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置485扩展轴急停加减速度
         * @param [in] acc 485扩展轴急停加速度
         * @param [in] dec 485扩展轴急停减速度
         * @return  错误码
         */
        public int AuxServoSetEmergencyStopAcc(double acc, double dec)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.AuxServoSetEmergencyStopAcc(acc, dec);
                if (log != null)
                {
                    log.LogInfo($"AuxServoSetEmergencyStopAcc({acc}, {dec}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
	     * @brief 获取485扩展轴运动加减速度
	     * @param [out] acc 485扩展轴运动加速度
	     * @param [out] dec 485扩展轴运动减速度
	     * @return  错误码
	     */
        public int AuxServoGetAcc(ref double acc, ref double dec)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.AuxServoGetAcc();
                if ((int)result[0] == 0)
                {
                    acc = (double)result[1];
                    dec = (double)result[2];
                }
                if (log != null)
                {
                    log.LogInfo($"AuxServoGetAcc(ref {acc}, ref {dec}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
	     * @brief 获取485扩展轴急停加减速度
	     * @param [out] acc 485扩展轴急停加速度
	     * @param [out] dec 485扩展轴急停减速度
	     * @return  错误码
	     */
        public int AuxServoGetEmergencyStopAcc(ref double acc, ref double dec)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.AuxServoGetEmergencyStopAcc();
                if ((int)result[0] == 0)
                {
                    acc = (double)result[1];
                    dec = (double)result[2];
                }
                if (log != null)
                {
                    log.LogInfo($"AuxServoGetEmergencyStopAcc(ref {acc}, ref {dec}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取末端通讯参数
        * @param param 末端通讯参数
        * @return  错误码
        */
        public int GetAxleCommunicationParam(ref AxleComParam getParam)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetAxleCommunicationParam();
                if ((int)result[0] == 0)
                {
                    getParam.baudRate = (int)result[1];
                    getParam.dataBit = (int)result[2];
                    getParam.stopBit = (int)result[3];
                    getParam.verify = (int)result[4];
                    getParam.timeout = (int)result[5];
                    getParam.timeoutTimes = (int)result[6];
                    getParam.period = (int)result[7];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleCommunicationParam(ref {getParam.baudRate}, ref {getParam.dataBit}, ref {getParam.stopBit}, ref {getParam.verify}, ref {getParam.timeout}, ref {getParam.timeoutTimes}, ref {getParam.period}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 设置末端通讯参数
        * @param param  末端通讯参数
        * @return  错误码
        */
        public int SetAxleCommunicationParam(AxleComParam param)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetAxleCommunicationParam(param.baudRate, param.dataBit, param.stopBit, param.verify, param.timeout, param.timeoutTimes, param.period);
                if (log != null)
                {
                    log.LogInfo($"SetAxleCommunicationParam({param.baudRate}, {param.dataBit}, {param.stopBit}, {param.verify}, {param.timeout}, {param.timeoutTimes}, {param.period}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置末端文件传输类型
         * @param [in] type 1-MCU升级文件；2-LUA文件
         * @return  错误码
         */
        public int SetAxleFileType(int type)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetAxleFileType(type);
                if (log != null)
                {
                    log.LogInfo($"SetAxleFileType({type}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置启用末端LUA执行
         * @param [in] enable 0-不启用；1-启用
         * @return  错误码
         */
        public int SetAxleLuaEnable(int enable)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetAxleLuaEnable(enable);
                if (log != null)
                {
                    log.LogInfo($"SetAxleLuaEnable({enable}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 末端LUA文件异常错误恢复
         * @param [in] status 0-不恢复；1-恢复
         * @return  错误码
         */
        public int SetRecoverAxleLuaErr(int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetRecoverAxleLuaErr(status);
                if (log != null)
                {
                    log.LogInfo($"SetRecoverAxleLuaErr({status}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取末端LUA执行使能状态
         * @param [out] status 0-未使能；1-已使能
         * @return  错误码
         */
        public int GetAxleLuaEnableStatus(ref int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetAxleLuaEnableStatus();
                if ((int)result[0] == 0)
                {
                    status = (int)result[1];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleLuaEnableStatus(ref {status}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置末端LUA末端设备启用类型
         * @param [in] forceSensorEnable 力传感器启用状态，0-不启用；1-启用
         * @param [in] gripperEnable 夹爪启用状态，0-不启用；1-启用
         * @param [in] IOEnable IO设备启用状态，0-不启用；1-启用
         * @param [in] dexhandEnable 灵巧手设备启用状态，0-不启用；1-启用
         * @param [in] suckerEnable 末端吸盘设备启用状态，0-不启用；1-启用；
         * 默认-1：不传或传-1时按原四参数下发，兼容未升级控制器
         * @return  错误码
         */
        public int SetAxleLuaEnableDeviceType(int forceSensorEnable, int gripperEnable, int IOEnable, int dexhandEnable, int suckerEnable = -1)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn;
                if (suckerEnable < 0)
                {
                    rtn = proxy.SetAxleLuaEnableDeviceType(forceSensorEnable, gripperEnable, IOEnable, dexhandEnable);
                }
                else
                {
                    rtn = proxy.SetAxleLuaEnableDeviceTypeEx(forceSensorEnable, gripperEnable, IOEnable, dexhandEnable, suckerEnable);
                }
                if (log != null)
                {
                    log.LogInfo($"SetAxleLuaEnableDeviceType({forceSensorEnable},{gripperEnable}, {IOEnable}, {dexhandEnable}, {suckerEnable}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取末端LUA末端设备启用类型
         * @param [out] forceSensorEnable 力传感器启用状态，0-不启用；1-启用
         * @param [out] gripperEnable 夹爪启用状态，0-不启用；1-启用
         * @param [out] IOEnable IO设备启用状态，0-不启用；1-启用
         * @param [out] dexhandEnable 灵巧手设备启用状态，0-不启用；1-启用
         * @return  错误码
         */
        public int GetAxleLuaEnableDeviceType(ref int forceSensorEnable, ref int gripperEnable, ref int IOEnable, ref int dexhandEnable)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetAxleLuaEnableDeviceType();
                if ((int)result[0] == 0)
                {
                    forceSensorEnable = (int)result[1];
                    gripperEnable = (int)result[2];
                    IOEnable = (int)result[3];
                    dexhandEnable = (int)result[4];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleLuaEnableDeviceType(ref {forceSensorEnable}, ref {gripperEnable}, ref {IOEnable}, ref {dexhandEnable}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取当前配置的末端设备
         * @param [out] forceSensorEnable 力传感器启用设备编号 0-未启用；1-启用
         * @param [out] gripperEnable 夹爪启用设备编号，0-不启用；1-启用
         * @param [out] IODeviceEnable IO设备启用设备编号，0-不启用；1-启用
         * @param [out] decHandEnable 灵巧手启用设备编号，0-不启用；1-启用
         * @return  错误码
         */
        public int GetAxleLuaEnableDevice(ref int[] forceSensorEnable, ref int[] gripperEnable, ref int[] IODeviceEnable, ref int[] decHandEnable)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                string resultStr = "";
                object[] result = proxy.GetAxleLuaEnableDevice();
                if ((int)result[0] == 0)
                {
                    resultStr = (string)result[1];
                    string[] parS = resultStr.Split(',');
                    if (parS.Length < 40)
                    {

                        log.LogError($"GetAxleLuaEnableDevice fail, {parS.Length}");
                        return -1;
                    }
                    for (int i = 0; i < 8; i++)
                    {
                        forceSensorEnable[i] = int.Parse(parS[i]);
                        gripperEnable[i] = int.Parse(parS[i + 8]);
                        IODeviceEnable[i] = int.Parse(parS[i + 16]);
                        decHandEnable[i] = int.Parse(parS[i + 24]);
                    }

                    return (int)result[0];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleLuaEnableDevice(ref {resultStr}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取末端LUA末端设备启用类型（含末端吸盘）
         * @param [out] forceSensorEnable 力传感器启用状态，0-不启用；1-启用
         * @param [out] gripperEnable 夹爪启用状态，0-不启用；1-启用
         * @param [out] IOEnable IO设备启用状态，0-不启用；1-启用
         * @param [out] dexhandEnable 灵巧手设备启用状态，0-不启用；1-启用
         * @param [out] suckerEnable 末端吸盘设备启用状态，0-不启用；1-启用
         * @return  错误码
         */
        public int GetAxleLuaEnableDeviceType(ref int forceSensorEnable, ref int gripperEnable, ref int IOEnable, ref int dexhandEnable, ref int suckerEnable)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetAxleLuaEnableDeviceType();
                if ((int)result[0] == 0)
                {
                    forceSensorEnable = (int)result[1];
                    gripperEnable = (int)result[2];
                    IOEnable = (int)result[3];
                    dexhandEnable = (int)result[4];
                    if (result.Length > 5)
                    {
                        suckerEnable = (int)result[5];
                    }
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleLuaEnableDeviceType(ref {forceSensorEnable}, ref {gripperEnable}, ref {IOEnable}, ref {dexhandEnable}, ref {suckerEnable}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取当前配置的末端设备（含末端吸盘）
         * @param [out] forceSensorEnable 力传感器启用设备编号 0-未启用；1-启用
         * @param [out] gripperEnable 夹爪启用设备编号，0-不启用；1-启用
         * @param [out] IODeviceEnable IO设备启用设备编号，0-不启用；1-启用
         * @param [out] decHandEnable 灵巧手启用设备编号，0-不启用；1-启用
         * @param [out] suckerEnable 末端吸盘启用设备编号，0-不启用；1-启用（逗号串第40~47项）
         * @return  错误码
         */
        public int GetAxleLuaEnableDevice(ref int[] forceSensorEnable, ref int[] gripperEnable, ref int[] IODeviceEnable, ref int[] decHandEnable, ref int[] suckerEnable)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (forceSensorEnable == null || gripperEnable == null || IODeviceEnable == null ||
                decHandEnable == null || suckerEnable == null ||
                forceSensorEnable.Length < 8 || gripperEnable.Length < 8 || IODeviceEnable.Length < 8 ||
                decHandEnable.Length < 8 || suckerEnable.Length < 8)
            {
                log?.LogError("GetAxleLuaEnableDevice invalid array, each array length must be at least 8");
                return (int)RobotError.ERR_PARAM_NUM;
            }

            try
            {
                string resultStr = "";
                object[] result = proxy.GetAxleLuaEnableDevice();
                if ((int)result[0] == 0)
                {
                    resultStr = (string)result[1];
                    string[] parS = resultStr.Split(',');
                    if (parS.Length != 48)
                    {
                        log.LogError($"GetAxleLuaEnableDevice fail, {parS.Length}");
                        return -1;
                    }
                    for (int i = 0; i < 8; i++)
                    {
                        forceSensorEnable[i] = int.Parse(parS[i]);
                        gripperEnable[i] = int.Parse(parS[i + 8]);
                        IODeviceEnable[i] = int.Parse(parS[i + 16]);
                        decHandEnable[i] = int.Parse(parS[i + 24]);
                        suckerEnable[i] = int.Parse(parS[i + 40]);
                    }

                    return (int)result[0];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleLuaEnableDevice(ref {resultStr}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置启用夹爪动作控制功能
         * @param [in] id 夹爪设备编号
         * @param [in] func func[0]-夹爪使能；func[1]-夹爪初始化；func[2]-位置设置；func[3]-速度设置；func[4]-力矩设置；func[6]-读夹爪状态；
               func[7]-读初始化状态；func[8]-读故障码；func[9]-读位置；func[10]-读速度；func[11]-读力矩; func[12]-旋转夹爪旋转圈数设置； 
               func[13]-旋转夹爪旋转速度设置； func[14]-旋转夹爪旋转力矩设置； func[15]-读旋转夹爪状态；func[16]-读旋转夹爪初始化状态；
               func[17]-读旋转夹爪圈数；func[18]-读旋转夹爪速度；func[19]-读旋转夹爪力矩；func[20]-多轴同步运动设置；func[21]-故障清除指令；
               func[22]-单轴运行状态；func[23]-所有轴运行状态；
         * @return  错误码
         */
        public int SetAxleLuaGripperFunc(int id, int[] func)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetAxleLuaGripperFunc(id, func);
                if (log != null)
                {
                    log.LogInfo($"SetAxleLuaGripperFunc({id},{func[0]},{func[1]}, {func[2]}, {func[3]}, {func[4]}, {func[5]}, {func[6]}, {func[7]}, {func[8]}, {func[9]}, {func[10]}, {func[11]}, {func[12]}, {func[13]}, {func[14]}, {func[15]}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
          * @brief 获取启用夹爪动作控制功能
          * @param [in] id 夹爪设备编号
          * @param [out] func func[0]-夹爪使能；func[1]-夹爪初始化；func[2]-位置设置；func[3]-速度设置；func[4]-力矩设置；func[6]-读夹爪状态；
               func[7]-读初始化状态；func[8]-读故障码；func[9]-读位置；func[10]-读速度；func[11]-读力矩; func[12]-旋转夹爪旋转圈数设置； 
               func[13]-旋转夹爪旋转速度设置； func[14]-旋转夹爪旋转力矩设置； func[15]-读旋转夹爪状态；func[16]-读旋转夹爪初始化状态；
               func[17]-读旋转夹爪圈数；func[18]-读旋转夹爪速度；func[19]-读旋转夹爪力矩；func[20]-多轴同步运动设置；func[21]-故障清除指令；
               func[22]-单轴运行状态；func[23]-所有轴运行状态；
          * @return  错误码
          */
        public int GetAxleLuaGripperFunc(int id, ref int[] func)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                string resultStr = "";
                object[] result = proxy.GetAxleLuaGripperFunc(id);
                if ((int)result[0] == 0)
                {
                    resultStr = (string)result[1];
                    string[] parS = resultStr.Split(',');
                    if (parS.Length != 32)
                    {
                        log.LogError($"GetAxleLuaGripperFunc fail, {parS.Length}");
                        return -1;
                    }
                    for (int i = 0; i < 32; i++)
                    {
                        func[i] = int.Parse(parS[i]);
                    }
                    if (log != null)
                    {
                        log.LogInfo($"GetAxleLuaGripperFunc({id},{func[0]},{func[1]}, {func[2]}, {func[3]}, {func[4]}, {func[5]}, {func[6]}, {func[7]}, {func[8]}, {func[9]}, {func[10]}, {func[11]}, {func[12]}, {func[13]}, {func[14]}, {func[15]}) : {(int)result[0]}");
                    }
                    return (int)result[0];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleLuaGripperFunc(ref {resultStr}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
          * @brief 设置控制器外设协议LUA文件名
          * @param [in] id 协议编号
          * @param [in] name lua文件名称 “CTRL_LUA_test.lua”
          * @return  错误码
          */
        public int SetCtrlOpenLUAName(int id, string name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetCtrlOpenLUAName(id, name);
                if (log != null)
                {
                    log.LogInfo($"SetCtrlOpenLUAName({id},{name}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取当前配置的控制器外设协议LUA文件名
        * @param [out] name 4个lua文件名称 “CTRL_LUA_test.lua”
        * @return  错误码
        */
        public int GetCtrlOpenLUAName(ref string[] name)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                string resultStr = "";
                object[] result = proxy.GetCtrlOpenLUAName();
                if ((int)result[0] == 0)
                {
                    resultStr = (string)result[1];
                    string[] parS = resultStr.Split(',');
                    if (parS.Length != 4)
                    {
                        log.LogError("GetCtrlOpenLUAName fail");
                        return -1;
                    }
                    for (int i = 0; i < 4; i++)
                    {
                        name[i] = parS[i];
                    }
                    return (int)result[0];
                }
                if (log != null)
                {
                    log.LogInfo($"GetCtrlOpenLUAName(ref {resultStr}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 加载控制器LUA协议
        * @param [in] id 控制器LUA协议编号
        * @return  错误码
        */
        public int LoadCtrlOpenLUA(int id)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LoadCtrlOpenLUA(id);
                if (log != null)
                {
                    log.LogInfo($"LoadCtrlOpenLUA({id}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 卸载控制器LUA协议
        * @param [in] id 控制器LUA协议编号
        * @return  错误码
        */
        public int UnloadCtrlOpenLUA(int id)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.UnloadCtrlOpenLUA(id);
                if (log != null)
                {
                    log.LogInfo($"UnloadCtrlOpenLUA({id}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 设置控制器LUA协议错误码
        * @param [in] id 控制器LUA协议编号
        * @return  错误码
        */
        private int SetCtrlOpenLuaErrCode(int id, int code)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetCtrlOpenLuaErrCode(id, code);
                if (log != null)
                {
                    log.LogInfo($"SetCtrlOpenLuaErrCode({id},{code}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 机器人Ethercat从站文件写入
        * @param [in] type 从站文件类型，1-升级从站文件；2-升级从站配置文件
        * @param [in] slaveID 从站号
        * @param [in] fileName 上传文件名
        * @return  错误码
        */
        public int SlaveFileWrite(int type, int slaveID, string fileName)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SlaveFileWrite(type, slaveID, fileName);
                if (log != null)
                {
                    log.LogInfo($"SlaveFileWrite({type},{slaveID},{fileName}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 机器人Ethercat从站进入boot模式
        * @return  错误码
        */
        public int SetSysServoBootMode()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetSysServoBootMode();
                if (log != null)
                {
                    log.LogInfo($"SetSysServoBootMode() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /** 
        * @brief 上传末端Lua开放协议文件
        * @param filePath 本地lua文件路径名 ".../AXLE_LUA_End_DaHuan.lua"
        * @return 错误码 
        */
        public int AxleLuaUpload(string filePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            FileInfo fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists)
            {
                return (int)RobotError.ERR_UPLOAD_FILE_NOT_FOUND;
            }

            int rtn = FileUpLoad(10, filePath);
            Thread.Sleep(3000);
            if (rtn == 0)
            {
                String fileName = fileInfo.Name;
                RobotEnable(0);
                
                rtn = SetAxleFileType(2);
           
                if (rtn != 0)
                {
                    return -1;
                }
                Thread.Sleep(2000);
                rtn = SetSysServoBootMode();
                if (rtn != 0)
                {
                    return -1;
                }

                Thread.Sleep(5000);
                rtn = SlaveFileWrite(1, 7, fileName);
                Thread.Sleep(3000);
                if (rtn != 0)
                {
                    return -1;
                }
                return 0;
            }
            else
            {
                if (log != null)
                {
                    log.LogError($"LuaUpLoadUpdate({filePath}) : {rtn}");
                }
                return rtn;
            }
        }
        /**
        * @brief  获取旋转夹爪的旋转圈数
        * @param  [out] fault  0-无错误，1-有错误
        * @param  [out] num  旋转圈数
        * @return  错误码
        */
        public int GetGripperRotNum(ref UInt16 fault, ref double num)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                num = robot_state_pkg.gripperRotNum;
            }
            else
            {
                errcode = g_sock_com_err;
            }


            return errcode;
        }
        /**
        * @brief  获取旋转夹爪的旋转速度百分比
        * @param  [out] fault  0-无错误，1-有错误
        * @param  [out] speed  旋转速度百分比
        * @return  错误码
        */
        public int GetGripperRotSpeed(ref UInt16 fault, ref int speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                speed = robot_state_pkg.gripperRotSpeed;
            }
            else
            {
                errcode = g_sock_com_err;
            }
            return errcode;
        }
        /**
        * @brief  获取旋转夹爪的旋转力矩百分比
        * @param  [out] fault  0-无错误，1-有错误
        * @param  [out] torque  旋转力矩百分比
        * @return  错误码
        */
        public int GetGripperRotTorque(ref UInt16 fault, ref int torque)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                fault = robot_state_pkg.gripper_fault;
                torque = robot_state_pkg.gripperRotTorque;
            }
            else
            {
                errcode = g_sock_com_err;
            }

            return errcode;
        }
        /**
        * @brief 开始Ptp运动FIR滤波
        * @param [in] maxAcc 最大加速度极值(deg/s2)
        * @param [in] maxJek 统一关节急动度极值(deg/s3)
        * @return 错误码
        */
        public int PtpFIRPlanningStart(double maxAcc, double maxJek=1000)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PtpFIRPlanningStart(maxAcc, maxJek);
                if (log != null)
                {
                    log.LogInfo($"PtpFIRPlanningStart({maxAcc}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }
        /**
        * @brief 上传轨迹J文件
        * @param [in] filePath 上传轨迹文件的全路径名   C://test/testJ.txt
        * @return 错误码
        */
        public int TrajectoryJUpLoad(string filePath)
        {
            return FileUpLoad(20, filePath);
        }

        /**
         * @brief 删除轨迹J文件
         * @param [in] fileName 文件名称 testJ.txt
         * @return 错误码
         */

        public int TrajectoryJDelete(string fileName)
        {
            return FileDelete(20, fileName);
        }
        /**
        * @brief 关闭Ptp运动FIR滤波
        * @return 错误码
        */
        public int PtpFIRPlanningEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PtpFIRPlanningEnd();
                if (log != null)
                {
                    log.LogInfo($"PtpFIRPlanningEnd:({rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 开始LIN、ARC运动FIR滤波
        * @param [in] maxAccLin 线加速度极值(mm/s2)
        * @param [in] maxAccDeg 角加速度极值(deg/s2)
        * @param [in] maxJerkLin 线加加速度极值(mm/s3)
        * @param [in] maxJerkDeg 角加加速度极值(deg/s3)
        * @return 错误码
        */
        public int LinArcFIRPlanningStart(double maxAccLin, double maxAccDeg, double maxJerkLin, double maxJerkDeg)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LinArcFIRPlanningStart(maxAccLin, maxAccDeg, maxJerkLin, maxJerkDeg);
                if (log != null)
                {
                    log.LogInfo($"LinArcFIRPlanningStart:({rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 关闭LIN、ARC运动FIR滤波
        * @return 错误码
        */
        public int LinArcFIRPlanningEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.LinArcFIRPlanningEnd();
                if (log != null)
                {
                    log.LogInfo($"LinArcFIRPlanningEnd:({rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 根据点位信息计算工具坐标系
        * @param [in] method 计算方法；0-四点法；1-六点法
        * @param [in] pos 关节位置组，四点法时数组长度为4个，六点法时数组长度为6个
        * @return 错误码
        */

        public int ComputeToolCoordWithPoints(int method, JointPos[] pos, ref DescPose coordRtn)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                double[] param0 = new double[6];
                double[] param1 = new double[6];
                double[] param2 = new double[6];
                double[] param3 = new double[6];
                double[] param4 = new double[6];
                double[] param5 = new double[6];

                // 填充前4行的数据
                for (int j = 0; j < 6; j++)
                {
                    param0[j] = pos[0].jPos[j];
                    param1[j] = pos[1].jPos[j];
                    param2[j] = pos[2].jPos[j];
                    param3[j] = pos[3].jPos[j];
                }

                // 根据 method 填充最后两行的数据
                if (method == 0)
                {
                    for (int j = 0; j < 6; j++)
                    {
                        param4[j] = 0.0;
                        param5[j] = 0.0;
                    }
                }
                else if (method == 1)
                {
                    for (int j = 0; j < 6; j++)
                    {
                        param4[j] = pos[4].jPos[j];
                        param5[j] = pos[5].jPos[j];
                    }
                }
                object[] result = proxy.ComputeToolCoordWithPoints(method, param0, param1, param2, param3, param4, param5);
                if ((int)result[0] == 0)
                {
                    coordRtn.tran.x = (double)result[1];
                    coordRtn.tran.y = (double)result[2];
                    coordRtn.tran.z = (double)result[3];
                    coordRtn.rpy.rx = (double)result[4];
                    coordRtn.rpy.ry = (double)result[5];
                    coordRtn.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ComputeToolCoordWithPoints:({(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 根据点位信息计算工件坐标系
        * @param [in] method 计算方法；0：原点-x轴-z轴  1：原点-x轴-xy平面
        * @param [in] pos 三个TCP位置组
        * @param [in] refFrame 参考坐标系
        * @return 错误码
        */
        public int ComputeWObjCoordWithPoints(int method, DescPose[] pos, int refFrame, ref DescPose coordRtn)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                double[] param0 = new double[6];
                double[] param1 = new double[6];
                double[] param2 = new double[6];
                param0[0] = pos[0].tran.x;
                param0[1] = pos[0].tran.y;
                param0[2] = pos[0].tran.z;
                param0[3] = pos[0].rpy.rx;
                param0[4] = pos[0].rpy.ry;
                param0[5] = pos[0].rpy.rz;

                // 填充 param1
                param1[0] = pos[1].tran.x;
                param1[1] = pos[1].tran.y;
                param1[2] = pos[1].tran.z;
                param1[3] = pos[1].rpy.rx;
                param1[4] = pos[1].rpy.ry;
                param1[5] = pos[1].rpy.rz;

                // 填充 param2
                param2[0] = pos[2].tran.x;
                param2[1] = pos[2].tran.y;
                param2[2] = pos[2].tran.z;
                param2[3] = pos[2].rpy.rx;
                param2[4] = pos[2].rpy.ry;
                param2[5] = pos[2].rpy.rz;
                object[] result = proxy.ComputeWObjCoordWithPoints(method, param0, param1, param2, refFrame);
                if ((int)result[0] == 0)
                {
                    coordRtn.tran.x = (double)result[1];
                    coordRtn.tran.y = (double)result[2];
                    coordRtn.tran.z = (double)result[3];
                    coordRtn.rpy.rx = (double)result[4];
                    coordRtn.rpy.ry = (double)result[5];
                    coordRtn.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"LinArcFIRPlanningEnd:({(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 设置机器人焊接电弧意外中断检测参数
        * @param [in] checkEnable 是否使能检测；0-不使能；1-使能
        * @param [in] arcInterruptTimeLength 电弧中断确认时长(ms)
        * @return 错误码
        */
        public int WeldingSetCheckArcInterruptionParam(int checkEnable, int arcInterruptTimeLength)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WeldingSetCheckArcInterruptionParam(checkEnable, arcInterruptTimeLength);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCheckArcInterruptionParam:({rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 获取机器人焊接电弧意外中断检测参数
        * @param [out] checkEnable 是否使能检测；0-不使能；1-使能
        * @param [out] arcInterruptTimeLength 电弧中断确认时长(ms)
        * @return 错误码
        */
        public int WeldingGetCheckArcInterruptionParam(ref int checkEnable, ref int arcInterruptTimeLength)
        {

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] rtn = proxy.WeldingGetCheckArcInterruptionParam();
                checkEnable = (int)rtn[1];
                arcInterruptTimeLength = (int)rtn[2];
                if (log != null)
                {
                    log.LogInfo($"WeldingGetCheckArcInterruptionParam:({rtn}");
                }
                return (int)rtn[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 设置机器人焊接中断恢复参数
        * @param[in] enable 是否使能焊接中断恢复
        * @param[in] length 焊缝重叠距离(mm)
        * @param[in] velocity 机器人回到再起弧点速度百分比(0-100)
        * @param[in] moveType 机器人运动到再起弧点方式；0-LIN；1-PTP
        * @return 错误码
        */
        public int WeldingSetReWeldAfterBreakOffParam(int enable, double length, double velocity, int moveType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WeldingSetReWeldAfterBreakOffParam(enable, length, velocity, moveType);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetReWeldAfterBreakOffParam:({rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 获取机器人焊接中断恢复参数
        * @param [out] enable 是否使能焊接中断恢复
        * @param [out] length 焊缝重叠距离(mm)
        * @param [out] velocity 机器人回到再起弧点速度百分比(0-100)
        * @param [out] moveType 机器人运动到再起弧点方式；0-LIN；1-PTP
        * @return 错误码
        */
        public int WeldingGetReWeldAfterBreakOffParam(ref int enable, ref double length, ref double velocity, ref int moveType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.WeldingGetReWeldAfterBreakOffParam();
                enable = (int)result[1];
                length = (double)result[2];
                velocity = (double)result[3];
                moveType = (int)result[4];
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCheckArcInterruptionParam:({(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 设置机器人焊接中断后恢复焊接
        * @return 错误码
        */
        public int WeldingStartReWeldAfterBreakOff()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int result = proxy.WeldingStartReWeldAfterBreakOff();
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCheckArcInterruptionParam:({result}");
                }
                return result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 设置机器人焊接中断后退出焊接
        * @return 错误码
        */
        public int WeldingAbortWeldAfterBreakOff()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int result = proxy.WeldingAbortWeldAfterBreakOff();
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCheckArcInterruptionParam:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        public int LaserSensorRecord(int status, int delayMode, int delayTime, int delayDisExAxisNum, double delayDis, double sensitivePara, double speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int result = proxy.LaserSensorRecord(status, delayMode, delayTime, delayDisExAxisNum, delayDis, sensitivePara, speed);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCheckArcInterruptionParam:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief  摆动渐变开始
        * @param [in] weaveChangeFlag 1-变摆动参数；2-变摆动参数+焊接速度
        * @param [in] weaveNum 摆动编号 
        * @param [in] velStart 焊接开始速度，(cm/min)
        * @param [in] velEnd 焊接结束速度，(cm/min)
        * @return  错误码
        */
        public int WeaveChangeStart(int weaveChangeFlag, int weaveNum, double velStart, double velEnd)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int result = proxy.WeaveChangeStart(weaveChangeFlag, weaveNum, velStart, velEnd);
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCheckArcInterruptionParam:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief  摆动渐变结束
        * @return  错误码
        * @version  3.7.9
        */
        public int WeaveChangeEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int result = proxy.WeaveChangeEnd();
                if (log != null)
                {
                    log.LogInfo($"WeldingSetCheckArcInterruptionParam:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief  轨迹预处理(轨迹前瞻)
        * @param  [in] name  轨迹文件名
        * @param  [in] mode 采样模式，0-不进行采样；1-等数据间隔采样；2-等误差限制采样
        * @param  [in] errorLim 误差限制，使用直线拟合生效
        * @param  [in] type 平滑方式，0-贝塞尔平滑
        * @param  [in] precision 平滑精度，使用贝塞尔平滑时生效
        * @param  [in] vamx 设定的最大速度，mm/s
        * @param  [in] amax 设定的最大加速度，mm/s2
        * @param  [in] jmax 设定的最大加加速度，mm/s3
        * @param  [in] flag 匀速前瞻开启开关 0-不开启；1-开启
        * @return  错误码     3.8.0
        */
        public int LoadTrajectoryLA(string name, int mode, double errorLim, int type, double precision, double vamx, double amax, double jmax, int flag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int result = proxy.LoadTrajectoryLA(name, mode, errorLim, type, precision, vamx, amax, jmax,flag);

                if (log != null)
                {
                    log.LogInfo($"LoadTrajectoryLA:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief  轨迹复现(轨迹前瞻)
        * @return  错误码    3.8.0
        */
        public int MoveTrajectoryLA()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int result = proxy.MoveTrajectoryLA();

                if (log != null)
                {
                    log.LogInfo($"MoveTrajectoryLA:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief  自定义碰撞检测阈值功能开始，设置关节端和TCP端的碰撞检测阈值
        * @param  [in] flag 1-仅关节检测开启；2-仅TCP检测开启；3-关节和TCP检测同时开启
        * @param  [in] jointDetectionThreshould 关节碰撞检测阈值 j1-j6
        * @param  [in] tcpDetectionThreshould TCP碰撞检测阈值，xyzabc
        * @param  [in] block 0-非阻塞；1-阻塞
        * @return  错误码
        */
        public int CustomCollisionDetectionStart(int flag, double[] jointDetectionThreshould, double[] tcpDetectionThreshould, int block)
        {

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            double[] param0 = new double[6];
            double[] param1 = new double[6];
            param0[0] = jointDetectionThreshould[0];
            param0[1] = jointDetectionThreshould[1];
            param0[2] = jointDetectionThreshould[2];
            param0[3] = jointDetectionThreshould[3];
            param0[4] = jointDetectionThreshould[4];
            param0[5] = jointDetectionThreshould[5];

            // 填充 param1
            param1[0] = tcpDetectionThreshould[0];
            param1[1] = tcpDetectionThreshould[1];
            param1[2] = tcpDetectionThreshould[2];
            param1[3] = tcpDetectionThreshould[3];
            param1[4] = tcpDetectionThreshould[4];
            param1[5] = tcpDetectionThreshould[5];

            try
            {
                int errcode = proxy.CustomCollisionDetectionStart(flag, param0, param1, block);

                if (log != null)
                {
                    log.LogInfo($"CustomCollisionDetectionEnd:({errcode}");
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  自定义碰撞检测阈值功能关闭
         * @return  错误码
         */
        public int CustomCollisionDetectionEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            try
            {
                int result = proxy.CustomCollisionDetectionEnd();

                if (log != null)
                {
                    log.LogInfo($"CustomCollisionDetectionEnd:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
      * @brief 加速度平滑开启
      * @param  [in] saveFlag 是否断电保存
      * @return  错误码
      */
        public int AccSmoothStart(bool saveFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int param = saveFlag ? 1 : 0;
                //Console.WriteLine($"AccSmoothStart 1");
                int result = proxy.AccSmoothStart(param);
                //Console.WriteLine($"AccSmoothStart 2:({result}");
                if (log != null)
                {
                    log.LogInfo($"AccSmoothStart:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 加速度平滑关闭
         * @param  [in] saveFlag 是否断电保存
         * @return  错误码
         */
        public int AccSmoothEnd(bool saveFlag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            try
            {
                int param = saveFlag ? 1 : 0;
                int result = proxy.AccSmoothEnd(param);

                if (log != null)
                {
                    log.LogInfo($"AccSmoothEnd:({result}");
                }
                return (int)result;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief  控制器日志下载
        * @param [in] savePath 保存文件路径"D://zDown/"
        * @return  错误码
        */
        public int RbLogDownload(string savePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            try
            {
                errcode = proxy.RbLogDownloadPrepare();

                if (0 != errcode)
                {
                    log.LogInfo("RbLogDownloadPrepare fail.");

                    return errcode;
                }
                log.LogInfo("RbLogDownloadPrepare success.");

                string fileName = "rblog.tar.gz";
                errcode = FileDownLoad(1, fileName, savePath);
                return errcode;
            }
            catch
            {
                log.LogInfo("execute RbLogDownloadPrepare fail.");

                return (int)RobotError.ERR_SAVE_FILE_PATH_NOT_FOUND;
            }

        }

        /**
         * @brief 所有数据源下载
         * @param [in] savePath 保存文件路径"D://zDown/"
         * @return  错误码
         */
        public int AllDataSourceDownload(string savePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            try
            {
                errcode = proxy.AllDataSourceDownloadPrepare();

                if (0 != errcode)
                {
                    log.LogInfo("AllDataSourceDownloadPrepare fail.");

                    return errcode;
                }
                log.LogInfo("AllDataSourceDownloadPrepare success.");

                string fileName = "alldatasource.tar.gz";
                errcode = FileDownLoad(2, fileName, savePath);
                return errcode;
            }
            catch
            {

                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }

        }

        /**
         * @brief 数据备份包下载
         * @param [in] savePath 保存文件路径"D://zDown/"
         * @return  错误码
         */
        public int DataPackageDownload(string savePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            try
            {
                errcode = proxy.DataPackageDownloadPrepare();

                if (0 != errcode)
                {
                    log.LogInfo("DataPackageDownloadPrepare fail.");

                    return errcode;
                }
                log.LogInfo("DataPackageDownloadPrepare success.");

                string fileName = "fr_user_data.tar.gz";
                errcode = FileDownLoad(3, fileName, savePath);
                return errcode;
            }
            catch
            {
                log.LogInfo("execute DataPackageDownloadPrepare fail.");

                return (int)RobotError.ERR_OTHER;
            }

        }

        /**
         * @brief 获取控制箱SN码
         * @param [out] SNCode 控制箱SN码
         * @return 错误码
         */
        public int GetRobotSN(ref string SNCode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            int errcode = 0;
            try
            {
                object[] result = proxy.GetRobotSN();

                errcode = (int)result[0];

                if (0 == errcode)
                {
                    SNCode = (string)result[1];
                }
                else
                {
                    log.LogInfo($"GetRobotSN fail, errcode is: {errcode}");
                }
                return errcode;
            }
            catch
            {
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 关闭机器人操作系统
         * @return 错误码
         */
        public int ShutDownRobotOS()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                // 调用远程方法 "ShutDownRobotOS"
                int errcode = proxy.ShutDownRobotOS();

                // 返回错误码
                return errcode;
            }
            catch
            {
                // 捕获异常，记录日志（可选）
                // 返回预定义的错误码
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 传送带通讯输入检测
        * @param [in] timeout 等待超时时间ms
        * @return 错误码
        */
        public int ConveyorComDetect(int timeout)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.ConveyorComDetect(timeout);


                return errcode;
            }
            catch
            {
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 传送带通讯输入检测触发
         * @return 错误码
         */
        public int ConveyorComDetectTrigger()
        {
            // 1. 检查Socket通信错误
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            int errcode = 0;

            // 2. 替换C++的静态计数器（C# 没有局部静态变量，改用类级别字段）
            if (_conveyorCounter == null)
            {
                _conveyorCounter = 0;
            }

            // 3. 直接赋值字符串（不再需要清空缓冲区）
            g_sendbuf = $"/f/bIII{_conveyorCounter}III1149III26IIIConveyorComDetectTrigger()III/b/f";

            // 4. 计数器递增
            _conveyorCounter++;
            is_sendcmd = true;

            // 5. 记录日志
            log.LogInfo("ConveyorComDetectTrigger().");

            // 6. 返回错误码（原C++代码缺少返回值，这里返回errcode）
            return errcode;
        }
        /**
      * @brief 电弧跟踪焊机电流反馈AI通道选择
      * @param [in]  channel 通道；0-扩展AI0；1-扩展AI1；2-扩展AI2；3-扩展AI3；4-控制箱AI0；5-控制箱AI1
      * @return 错误码
      */
        public int ArcWeldTraceAIChannelCurrent(int channel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.ArcWeldTraceAIChannelCurrent(channel);


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 电弧跟踪焊机电压反馈AI通道选择
         * @param [in]  channel 通道；0-扩展AI0；1-扩展AI1；2-扩展AI2；3-扩展AI3；4-控制箱AI0；5-控制箱AI1
         * @return 错误码
         */
        public int ArcWeldTraceAIChannelVoltage(int channel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.ArcWeldTraceAIChannelVoltage(channel);


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 电弧跟踪焊机电流反馈转换参数
         * @param [in] AILow AI通道下限，默认值0V，范围[0-10V]
         * @param [in] AIHigh AI通道上限，默认值10V，范围[0-10V]
         * @param [in] currentLow AI通道下限对应焊机电流值，默认值0V，范围[0-200V]
         * @param [in] currentHigh AI通道上限对应焊机电流值，默认值100V，范围[0-200V]
         * @return 错误码
         */
        public int ArcWeldTraceCurrentPara(double AILow, double AIHigh, double currentLow, double currentHigh)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.ArcWeldTraceCurrentPara(AILow, AIHigh, currentLow, currentHigh);


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    Console.WriteLine("wertyuio");
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 电弧跟踪焊机电压反馈转换参数
         * @param [in] AILow AI通道下限，默认值0V，范围[0-10V]
         * @param [in] AIHigh AI通道上限，默认值10V，范围[0-10V]
         * @param [in] voltageLow AI通道下限对应焊机电压值，默认值0V，范围[0-200V]
         * @param [in] voltageHigh AI通道上限对应焊机电压值，默认值100V，范围[0-200V]
         * @return 错误码
         */
        public int ArcWeldTraceVoltagePara(double AILow, double AIHigh, double voltageLow, double voltageHigh)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.ArcWeldTraceVoltagePara(AILow, AIHigh, voltageLow, voltageHigh);


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }
        /**
		 * @brief 设置焊接电压渐变开始
		 * @param [in] IOType 控制类型；0-控制箱IO；1-数字通信协议(UDP);2-数字通信协议(ModbusTCP)
		 * @param [in] voltageStart 起始焊接电压(V)
		 * @param [in] voltageEnd 终止焊接电压(V)
		 * @param [in] AOIndex 控制箱AO端口号(0-1)
		 * @param [in] blend 是否平滑 0-不平滑；1-平滑
		 * @return 错误码
		 */
        public int WeldingSetVoltageGradualChangeStart(int IOType, double voltageStart, double voltageEnd, int AOIndex, int blend)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.WeldingSetVoltageGradualChangeStart(IOType, voltageStart, voltageEnd, AOIndex, blend);


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }

        }

        /**
         * @brief 设置焊接电压渐变结束
         * @return 错误码
         */
        public int WeldingSetVoltageGradualChangeEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.WeldingSetVoltageGradualChangeEnd();


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 设置焊接电流渐变开始
         * @param [in] IOType 控制类型；0-控制箱IO；1-数字通信协议(UDP);2-数字通信协议(ModbusTCP)
         * @param [in] voltageStart 起始焊接电流(A)
         * @param [in] voltageEnd 终止焊接电流(A)
         * @param [in] AOIndex 控制箱AO端口号(0-1)
         * @param [in] blend 是否平滑 0-不平滑；1-平滑
         * @return 错误码
         */
        public int WeldingSetCurrentGradualChangeStart(int IOType, double currentStart, double currentEnd, int AOIndex, int blend)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.WeldingSetCurrentGradualChangeStart(IOType, currentStart, currentEnd, AOIndex, blend);


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }

        }

        /**
         * @brief 设置焊接电流渐变结束
         * @return 错误码
         */
        public int WeldingSetCurrentGradualChangeEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            int errcode = 0;
            try
            {
                errcode = proxy.WeldingSetCurrentGradualChangeEnd();


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
        * @brief 获取SmartTool按钮状态
        * @param [out] state SmartTool手柄按钮状态;(bit0:0-通信正常；1-通信掉线；bit1-撤销操作；bit2-清空程序；
        bit3-A键；bit4-B键；bit5-C键；bit6-D键；bit7-E键；bit8-IO键；bit9-手自动；bit10开始)
        * @return 错误码
        */
        public int GetSmarttoolBtnState(ref int state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            state = robot_state_pkg.smartToolState;

            return 0;
        }

        /**
        * @brief 获取扩展轴坐标系
        * @param [out] coord 扩展轴坐标系
        * @return 错误码
        */
        public int ExtAxisGetCoord(ref DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.ExtAxisGetCoord();
                if ((int)result[0] == 0)
                {
                    coord.tran.x = (double)result[1];
                    coord.tran.y = (double)result[2];
                    coord.tran.z = (double)result[3];
                    coord.rpy.rx = (double)result[4];
                    coord.rpy.ry = (double)result[5];
                    coord.rpy.rz = (double)result[6];
                }
                if (log != null)
                {
                    log.LogInfo($"ExtAxisGetCoord(ref {coord.tran.x},ref {coord.tran.y},ref {coord.tran.z},ref {coord.rpy.rx},ref {coord.rpy.ry},ref {coord.rpy.rz}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }
        /**
        * @brief 下发SCP指令
        * @param [in] mode 0-上传（上位机->控制器），1-下载（控制器->上位机）
        * @param [in] sshname 上位机用户名
        * @param [in] sship 上位机ip地址
        * @param [in] usr_file_url 上位机文件路径
        * @param [in] robot_file_url 机器人控制器文件路径
        * @return 错误码
        */
        public int SetSSHScpCmd(int mode, string sshname, string sship, string usr_file_url, string robot_file_url)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int errcode = proxy.SetSSHScpCmd(mode, sshname, sship, usr_file_url, robot_file_url);


                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
        * @brief  力传感器辅助拖动
        * @param  [in] status 控制状态，0-关闭；1-开启
        * @param  [in] asaptiveFlag 自适应开启标志，0-关闭；1-开启
        * @param  [in] interfereDragFlag 干涉区拖动标志，0-关闭；1-开启
        * @param  [in] ingularityConstraintsFlag 奇异点策略，0-规避；1-穿越
        * @param  [in] forceCollisionFlag 辅助拖动时机器人碰撞检测标志；0-关闭；1-开启
        * @param  [in] M 惯性系数
        * @param  [in] B 阻尼系数
        * @param  [in] K 刚度系数
        * @param  [in] F 拖动六维力阈值
        * @param  [in] Fmax 最大拖动力限制
        * @param  [in] Vmax 最大关节速度限制
        * @return  错误码
        */
        public int EndForceDragControl(int status, int asaptiveFlag, int interfereDragFlag, int ingularityConstraintsFlag, int forceCollisionFlag, double[] M, double[] B, double[] K, double[] F, double Fmax, double Vmax)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }


            try
            {
                int rtn = proxy.EndForceDragControl(status, asaptiveFlag, interfereDragFlag, ingularityConstraintsFlag, forceCollisionFlag, M, B, K, F, Fmax, Vmax);
                if (log != null)
                {
                    log.LogInfo($"EndForceDragControl({status}, {asaptiveFlag}, {interfereDragFlag}, {M}, {B}, {K}, {F}, {Fmax}, {Vmax}) : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }


        }

        /**
        * @brief 设置宽电压控制箱温度及风扇转速监控参数
        * @param [in] enable 0-不使能监测；1-使能监测
        * @param [in] period 监测周期(s),范围1-100
        * @return 错误码
        */
        public int SetWideBoxTempFanMonitorParam(int enable, int period)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }


            try
            {
                int rtn = proxy.SetWideBoxTempFanMonitorParam(enable, period);
                if (log != null)
                {
                    log.LogInfo($"SetWideBoxTempFanMonitorParam({enable}, {period} : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 获取宽电压控制箱温度及风扇转速监控参数
         * @param [out] enable 0-不使能监测；1-使能监测
         * @param [out] period 监测周期(s),范围1-100
         * @return 错误码
         */
        public int GetWideBoxTempFanMonitorParam(ref int enable, ref int period)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }
            try
            {
                object[] result = proxy.GetWideBoxTempFanMonitorParam();
                if ((int)result[0] == 0)
                {
                    enable = (int)result[1];
                    period = (int)result[2];
                }
                if (log != null)
                {
                    log.LogInfo($"GetWideBoxTempFanMonitorParam(ref {enable},ref {period}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
      * @brief 设置焦点标定点
      * @param [in] pointNum 焦点标定点编号 1-8
      * @param [in] point 标定点坐标
      * @return 错误码
      */
        public int SetFocusCalibPoint(int pointNum, DescPose point)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                double[] desc = new double[6] { point.tran.x, point.tran.y, point.tran.z, point.rpy.rx, point.rpy.ry, point.rpy.rz };
                int rtn = proxy.SetFocusCalibPoint(pointNum, desc);
                if (log != null)
                {
                    log.LogInfo($"SetFocusCalibPoint({pointNum}, {point.tran.x}, {point.tran.y}, {point.tran.z}, {point.rpy.rx}, {point.rpy.ry}, {point.rpy.rz} : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 计算焦点标定结果
         * @param [in] pointNum 标定点个数
         * @param [out] resultPos 标定结果XYZ
         * @param [out] accuracy 标定精度误差
         * @return 错误码
         */
        public int ComputeFocusCalib(int pointNum, ref DescTran resultPos, ref double accuracy)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.ComputeFocusCalib(pointNum);
                int rtn = (int)result[0];
                if (rtn == 0)
                {
                    resultPos.x = (double)result[1];
                    resultPos.y = (double)result[2];
                    resultPos.z = (double)result[3];
                    accuracy = (double)result[4];
 
                }
                if (log != null)
                {
                    log.LogInfo($"ComputeFocusCalib( {resultPos.x}, {resultPos.y} , {resultPos.z}, {accuracy}: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 开启焦点跟随
         * @param [in] kp 比例参数，默认50.0
         * @param [in] kpredict 前馈参数，默认19.0
         * @param [in] aMax 最大角加速度限制，默认1440°/s^2
         * @param [in] vMax 最大角速度限制，默认180°/s
         * @param [in] type 锁定X轴指向(0-参考输入矢量；1-水平；2-垂直)
         * @return 错误码
         */
        public int FocusStart(double kp, double kpredict, double aMax, double vMax, int type)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
      
                int rtn = proxy.FocusStart(kp, kpredict, aMax, vMax, type);
                if (log != null)
                {
                    log.LogInfo($"FocusStart({kp}, {kpredict}, {aMax} , {vMax} , {type}  : {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 停止焦点跟随
         * @return 错误码
         */
        public int FocusEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {

                int rtn = proxy.FocusEnd();
                if (log != null)
                {
                    log.LogInfo($"FocusEnd({rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 设置焦点坐标
         * @param [in] pos 焦点坐标XYZ
         * @return 错误码
         */
        public int SetFocusPosition(DescTran pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {

                int rtn = proxy.SetFocusPosition(pos.x, pos.y, pos.z);
                if (log != null)
                {
                    log.LogInfo($"FocusEnd({rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }

        }

        /**
        * @brief 设置编码器升级
        * @param [in] path 本地升级包全路径(D://zUP/XXXXX.bin)
        * @return 错误码
        */
        public int SetEncoderUpgrade(string path)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {

                int rtn = proxy.SetEncoderUpgrade(path);
                if (log != null)
                {
                    log.LogInfo($"FocusEnd({rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
         * @brief 设置关节固件升级
         * @param [in] type 升级文件类型；1-升级固件；2-升级从站配置文件
         * @param [in] path 本地升级包全路径(D://zUP/XXXXX.bin)
         * @return 错误码
         */
        public int SetJointFirmwareUpgrade(int type, string path)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            int errcode = FileUpLoad(2, path);
            if (errcode == 0)
            {
                log.LogInfo("JointFirmware Upload success!");

                string fileName = System.IO.Path.GetFileName(path);
                string pathInRobot = "/tmp/" + fileName;

                for (int i = 1; i < 7; i++)
                {
                    errcode = SlaveFileWrite(1, i, pathInRobot);
                    if (errcode != 0)
                    {
                        return errcode;
                    }
                }
            }
            else
            {
                log.LogError($"JointFirmware Upgrade fail. errcode is: {errcode}.");
            }
            return errcode;
        }

        /**
         * @brief 设置控制箱固件升级
         * @param [in] type 升级文件类型；1-升级固件；2-升级从站配置文件
         * @param [in] path 本地升级包全路径(D://zUP/XXXXX.bin)
         * @return 错误码
         */
        public int SetCtrlFirmwareUpgrade(int type, string path)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }


            int errcode = FileUpLoad(2, path);
            if (errcode == 0)
            {
                log.LogInfo("CtrlFirmware Upload success!");

                string fileName = Path.GetFileName(path);
                string pathInRobot = "/tmp/" + fileName;
                errcode = SlaveFileWrite(type, 0, pathInRobot);
            }
            else
            {
                log.LogError(string.Format("CtrlFirmware Upgrade fail. errcode is: {0}.", errcode));
            }

            return errcode;
        }

        /**
         * @brief 设置末端固件升级
         * @param [in] type 升级文件类型；1-升级固件；2-升级从站配置文件
         * @param [in] path 本地升级包全路径(D://zUP/XXXXX.bin)
         * @return 错误码
         */
        public int SetEndFirmwareUpgrade(int type, string path)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }


            int errcode = FileUpLoad(2, path);
            if (errcode == 0)
            {
                log.LogInfo("EndFirmware Upload success!");

                string fileName = Path.GetFileName(path);
                string pathInRobot = "/tmp/" + fileName;
                errcode = SlaveFileWrite(type, 7, pathInRobot);
            }
            else
            {
                log.LogError(string.Format("EndFirmware Upgrade fail. errcode is: {0}.", errcode));
            }

            return errcode;
        }

        /**
         * @brief 关节全参数配置文件升级
         * @param [in] path 本地升级包全路径(D://zUP/XXXXX.bin)
         * @return 错误码
         */
        public int JointAllParamUpgrade(string path)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            int errcode = FileUpLoad(5, path);
            if (0 == errcode)
            {
                try
                {

                    int rtn = proxy.JointAllParamUpgrade();
                    if (log != null)
                    {
                        log.LogInfo($"JointAllParamUpgrade{rtn}");
                    }
                    return rtn;
                }
                catch
                {
                    if (IsSockComError())
                    {
                        if (log != null)
                        {
                            log.LogError($"RPC exception");
                        }
                        return g_sock_com_err;
                    }
                    else
                    {
                        return (int)RobotError.ERR_RPC_ERROR;
                    }
                }
            }
            else
            {
                log.LogError(string.Format("JointAllParam Upgrade fail. errcode is: {0}.", errcode));
            }

            return errcode;
        }

        /**
         * @brief 数据备份包上传升级
         * @param [in] filePath 上传数据备份包文件路径；D://zUP/fr_user_data.tar.gz
         * @param [in] isSafetyParamUpgrade 是否升级安全配置参数，false-否；true-是，默认false
         * @param [in] pwd 安全密码；默认null时按原无参数接口下发，兼容旧版控制器
         * @return 错误码
         */
        public int DataPackageUpgrade(string filePath, bool isSafetyParamUpgrade = false, string pwd = null)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            int errcode = FileUpLoad(7, filePath);
            if (0 == errcode)
            {
                try
                {
                    int rtn;
                    // pwd 为 null 时保持原无参数调用，兼容旧固件；否则下发安全升级标志与密码
                    if (pwd == null)
                    {
                        rtn = proxy.DataPackageUpgrade();
                    }
                    else
                    {
                        rtn = proxy.DataPackageUpgradeEx(isSafetyParamUpgrade ? 1 : 0, pwd);
                    }
                    if (rtn != 0)
                    {
                        log?.LogError($"DataPackageUpgrade failed error code is: {rtn}");
                    }
                    return rtn;
                }
                catch
                {
                    if (IsSockComError())
                    {
                        log?.LogError("RPC exception");
                        return g_sock_com_err;
                    }
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }

            log?.LogError($"DataPackageUpgrade upload file fail. errcode is: {errcode}.");
            return errcode;
        }

        /**
         * @brief 获取数据备份包升级进度百分比
         * @param [out] progress 升级进度百分比[0-100], -1:升级失败
         * @return 错误码
         */
        public int GetDataPackageUpgradeProgress(ref int progress)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetDataPackageUpgradeProgress();
                int errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    progress = Convert.ToInt32(result[1]);
                }
                else
                {
                    log?.LogError($"execute GetDataPackageUpgradeProgress fail {errcode}");
                }
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"GetDataPackageUpgradeProgress exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取关节全参数升级进度百分比
         * @param [out] progress 升级进度百分比[0-100], -1:升级失败
         * @return 错误码
         */
        public int GetJointAllParamUpgradeProgress(ref int progress)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetJointAllParamUpgradeProgress();
                int errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    progress = Convert.ToInt32(result[1]);
                }
                else
                {
                    log?.LogError($"execute GetJointAllParamUpgradeProgress fail {errcode}");
                }
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"GetJointAllParamUpgradeProgress exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 激光传感器记录点
        * @param [in] coordID 激光传感器坐标系
        * @param [out] desc 激光传感器识别点笛卡尔位置
        * @param [out] joint 激光传感器识别点关节位置
        * @param [out] exaxis 激光传感器识别点扩展轴位置
        * @return 错误码
        */
        public int LaserRecordPoint(int coordID, ref DescPose desc, ref JointPos joint, ref ExaxisPos exaxis)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.LaserRecordPoint(coordID, 0, 100);

                int errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    string paramStr = (string)result[1];
                    string[] parS = paramStr.Split(',', (char)StringSplitOptions.None);

                    if (parS.Length != 16)
                    {
                        log.LogError("LaserRecordPoint size fail");
                        return -1;
                    }

                    // Parse and assign to DescPose
                    desc.tran.x = double.Parse(parS[6]);
                    desc.tran.y = double.Parse(parS[7]);
                    desc.tran.z = double.Parse(parS[8]);

                    desc.rpy.rx = double.Parse(parS[9]);
                    desc.rpy.ry = double.Parse(parS[10]);
                    desc.rpy.rz = double.Parse(parS[11]);

                    // Parse and assign to JointPos
                    for (int i = 0; i < 6; i++)
                    {
                        joint.jPos[i] = double.Parse(parS[i]);
                    }

                    // Parse and assign to ExaxisPos
                    for (int i = 0; i < 4; i++)
                    {
                        exaxis.ePos[i] = double.Parse(parS[12 + i]);
                    }
                }
                else
                {
                    log.LogError($"execute LaserRecordPoint fail {errcode}");
                }
                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }


        public int LaserTrackingSearchStart(int direction, DescTran directionPoint, int vel, int distance, int timeout, int posSensorNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {

                int rtn = proxy.LaserTrackingSearchStart(direction, directionPoint.x, directionPoint.y, directionPoint.z,vel, distance, timeout, posSensorNum);
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingSearchStart  direction:{direction}, directionPoint.x:{directionPoint.x}," +
                        $" {{directionPoint.y:{directionPoint.y}, directionPoint.z:{directionPoint.z}," +
                        $"vel:{vel}, distance:{distance}, timeout:{timeout}, posSensorNum:{posSensorNum},rtn:{rtn}");

                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        public int LaserTrackingSearchStop()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {

                int rtn = proxy.LaserTrackingSearchStop();
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingSearchStop: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
        * @brief  关节空间运动(重载函数 不需要输入笛卡尔位置)
        * @param  [in] jopublic int_pos  目标关节位置,单位deg
        * @param  [in] tool  工具坐标号，范围[0~14]
        * @param  [in] user  工件坐标号，范围[0~14]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] epos  扩展轴位置，单位mm
        * @param  [in] blendT [-1.0]-运动到位(阻塞)，[0~500.0]-平滑时间(非阻塞)，单位ms
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @return  错误码
        */
        public int MoveJ(JointPos joint_pos, int tool, int user, float vel, float acc, float ovl, ExaxisPos epos, float blendT, byte offset_flag, DescPose offset_pos)
        {
            //int rtn;
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            DescPose desc_pos = new DescPose(0, 0, 0, 0, 0, 0);
            int errcode = GetForwardKin(joint_pos, ref desc_pos);
            if (errcode != 0)
            {
                log.LogError($"MoveJ GetForwardKin failed rtn is{errcode}");
                return errcode;
            }

            errcode = MoveJ(joint_pos, desc_pos, tool, user, vel, acc, ovl, epos, blendT, offset_flag, offset_pos);

            return errcode;

        }

        /**
        * @brief  笛卡尔空间直线运动(重载函数2 不需要输入关节位置)
        * @param  [in] desc_pos   目标笛卡尔位姿
        * @param  [in] tool  工具坐标号，范围[1~15]
        * @param  [in] user  工件坐标号，范围[1~15]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
        * @param  [in] blendMode 过渡方式；0-内切过渡；1-角点过渡
        * @param  [in] epos  扩展轴位置，单位mm
        * @param  [in] search  0-不焊丝寻位，1-焊丝寻位
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
        * @param  [in] velAccParamMode 速度加速度参数模式；0-百分比；1-物理速度(mm/s)加速度(mm/s2)
        * @param  [in] overSpeedStrategy  超速处理策略，1-标准；2-超速时报错停止；3-自适应降速，默认为0
        * @param  [in] speedPercent  允许降速阈值百分比[0-100]，默认10%
        * @return  错误码
        */
        public int MoveL(DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendR, int blendMode, ExaxisPos epos, byte search, byte offset_flag, DescPose offset_pos, int config,int velAccParamMode, int overSpeedStrategy = 0, int speedPercent = 10)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            JointPos joint_pos = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            int errcode = GetInverseKin(0, desc_pos, config, ref joint_pos);
            if (errcode != 0)
            {
                log.LogError($"MoveL GetInverseKin failed rtn is {errcode}");
                return errcode;
            }
       
                errcode = MoveL(joint_pos, desc_pos, tool, user, vel, acc, ovl, blendR, blendMode, epos, search, offset_flag, offset_pos, ovl,velAccParamMode, overSpeedStrategy, speedPercent);

                return errcode;
        }



        public int MoveC(DescPose desc_pos_p, int ptool, int puser, float pvel, float pacc, ExaxisPos epos_p, byte poffset_flag, DescPose offset_pos_p, DescPose desc_pos_t, int ttool, int tuser, float tvel, float tacc, ExaxisPos epos_t, byte toffset_flag, DescPose offset_pos_t, float ovl, float blendR, int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            JointPos joint_pos_p = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            JointPos joint_pos_t = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            int errcode = GetInverseKin(0, desc_pos_p, config, ref joint_pos_p);
            if (errcode != 0)
            {
                log.LogError($"MoveC  GetInverseKin P failed rtn is {errcode}");
                return errcode;
            }

            errcode = GetInverseKin(0, desc_pos_t, config, ref joint_pos_t);
            if (errcode != 0)
            {
                log.LogError($"MoveC  GetInverseKin T failed rtn is{errcode}");
                return errcode;
            }
            errcode = MoveC(joint_pos_p, desc_pos_p, ptool, puser, pvel, pacc, epos_p, poffset_flag, offset_pos_p, joint_pos_t, desc_pos_t, ttool, tuser, tvel, tacc, epos_t, toffset_flag, offset_pos_t, ovl, blendR, ovl, 0);
            return errcode;

        }
        /**
       * @brief  笛卡尔空间圆弧运动 (重载函数1 不需要输入关节位置)
       * @param  [in] desc_pos_p   路径点笛卡尔位姿
       * @param  [in] ptool  工具坐标号，范围[0~14]
       * @param  [in] puser  工件坐标号，范围[0~14]
       * @param  [in] pvel  速度百分比，范围[0~100]
       * @param  [in] pacc  加速度百分比，范围[0~100],暂不开放
       * @param  [in] epos_p  扩展轴位置，单位mm
       * @param  [in] poffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
       * @param  [in] offset_pos_p  位姿偏移量
       * @param  [in] desc_pos_t   目标点笛卡尔位姿
       * @param  [in] ttool  工具坐标号，范围[0~14]
       * @param  [in] tuser  工件坐标号，范围[0~14]
       * @param  [in] tvel  速度百分比，范围[0~100]
       * @param  [in] tacc  加速度百分比，范围[0~100],暂不开放
       * @param  [in] epos_t  扩展轴位置，单位mm
       * @param  [in] toffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
       * @param  [in] offset_pos_t  位姿偏移量	 
       * @param  [in] ovl  速度缩放因子，范围[0~100]	 
       * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
       * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
       * @param  [in] velAccParamMode 速度加速度参数模式；0-百分比；1-物理速度(mm/s)加速度(mm/s2)
       * @return  错误码
       */
        public int MoveC(DescPose desc_pos_p, int ptool, int puser, float pvel, float pacc, ExaxisPos epos_p, byte poffset_flag, DescPose offset_pos_p, DescPose desc_pos_t, int ttool, int tuser, float tvel, float tacc, ExaxisPos epos_t, byte toffset_flag, DescPose offset_pos_t, float ovl, float blendR, int config, int velAccParamMode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            JointPos joint_pos_p = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            JointPos joint_pos_t = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            int errcode = GetInverseKin(0, desc_pos_p, config, ref joint_pos_p);
            if (errcode != 0)
            {
                log.LogError($"MoveC  GetInverseKin P failed rtn is {errcode}");
                return errcode;
            }

            errcode = GetInverseKin(0, desc_pos_t, config, ref joint_pos_t);
            if (errcode != 0)
            {
                log.LogError($"MoveC  GetInverseKin T failed rtn is{errcode}");
                return errcode;
            }
            errcode = MoveC(joint_pos_p, desc_pos_p, ptool, puser, pvel, pacc, epos_p, poffset_flag, offset_pos_p, joint_pos_t, desc_pos_t, ttool, tuser, tvel, tacc, epos_t, toffset_flag, offset_pos_t, ovl, blendR, ovl, velAccParamMode);
            return errcode;

        }

        /**
        * @brief  笛卡尔空间整圆运动 (重载函数1 不需要输入关节位置)
        * @param  [in] desc_pos_p   路径点1笛卡尔位姿
        * @param  [in] ptool  工具坐标号，范围[1~15]
        * @param  [in] puser  工件坐标号，范围[1~15]
        * @param  [in] pvel  速度百分比，范围[0~100]
        * @param  [in] pacc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] epos_p  扩展轴位置，单位mm
        * @param  [in] desc_pos_t   路径点2笛卡尔位姿
        * @param  [in] ttool  工具坐标号，范围[1~15]
        * @param  [in] tuser  工件坐标号，范围[1~15]
        * @param  [in] tvel  速度百分比，范围[0~100]
        * @param  [in] tacc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] epos_t  扩展轴位置，单位mm
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @param  [in] oacc 加速度百分比
        * @param  [in] blendR -1：阻塞；0~1000：平滑半径
        * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
        *@param  [in] velAccParamMode 速度加速度参数模式；0-百分比；1-物理速度(mm/s)加速度(mm/s2)
        * @return  错误码
        */

        public int Circle(DescPose desc_pos_p, int ptool, int puser, float pvel, float pacc, ExaxisPos epos_p, DescPose desc_pos_t, int ttool, int tuser, float tvel, float tacc, ExaxisPos epos_t, float ovl, int offset_flag, DescPose offset_pos, double oacc, double blendR, int config,int velAccParamMode)
        {
            {
                if (IsSockComError())
                {
                    return g_sock_com_err;
                }

                if (GetSafetyCode() != 0)
                {
                    return GetSafetyCode();
                }
                JointPos joint_pos_p = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
                JointPos joint_pos_t = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
                int errcode = GetInverseKin(0, desc_pos_p, config, ref joint_pos_p);
                if (errcode != 0)
                {
                    log.LogError($"MoveC  GetInverseKin P failed rtn is {errcode}");
                    return errcode;
                }

                errcode = GetInverseKin(0, desc_pos_t, config, ref joint_pos_t);
                if (errcode != 0)
                {
                    log.LogError($"MoveC  GetInverseKin T failed rtn is{errcode}");
                    return errcode;
                }


                errcode = Circle(joint_pos_p, desc_pos_p, ptool, puser, pvel, pacc, epos_p, joint_pos_t, desc_pos_t, ttool, tuser, tvel, tacc, epos_t, ovl, offset_flag, offset_pos, oacc, blendR, velAccParamMode);
                return errcode;

            }

        }

        /**
        * @brief  笛卡尔空间螺旋线运动 (重载函数1 不需要输入关节位置)
        * @param  [in] desc_pos   目标笛卡尔位姿
        * @param  [in] tool  工具坐标号，范围[0~14]
        * @param  [in] user  工件坐标号，范围[0~14]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] epos  扩展轴位置，单位mm
        * @param  [in] ovl  速度缩放因子，范围[0~100]	 
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @param  [in] spiral_param  螺旋参数
        * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
        * @return  错误码
        */
        public int NewSpiral(DescPose desc_pos, int tool, int user, float vel, float acc, ExaxisPos epos, float ovl, byte offset_flag, DescPose offset_pos, SpiralParam spiral_param, int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            JointPos joint_pos = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            int errcode = GetInverseKin(0, desc_pos, config, ref joint_pos);
            if (errcode != 0)
            {
                log.LogError($"MoveL GetInverseKin failed rtn is {errcode}");
                return errcode;
            }

            errcode = NewSpiral(joint_pos, desc_pos, tool, user, vel, acc, epos, ovl, offset_flag, offset_pos, spiral_param);
            return errcode;
        }

        /**
        * @brief  关节空间样条运动 (重载函数1 不需要输入笛卡尔位置)
        * @param  [in] joint_pos  目标关节位置,单位deg
        * @param  [in] tool  工具坐标号，范围[0~14]
        * @param  [in] user  工件坐标号，范围[0~14]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]	
        * @return  错误码
        */
        public int SplinePTP(JointPos joint_pos, int tool, int user, float vel, float acc, float ovl)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            DescPose desc_pos = new DescPose(0, 0, 0, 0, 0, 0);
            int errcode = GetForwardKin(joint_pos, ref desc_pos);
            if (errcode != 0)
            {
                log.LogError($"MoveJ GetForwardKin failed rtn is{errcode}");
                return errcode;
            }

            errcode = SplinePTP(joint_pos, desc_pos, tool, user, vel, acc, ovl);
            return errcode;
        }

        /**
         * @brief 新样条指令点(重载函数1 不需要输入关节位置)
         * @param  [in] desc_pos   目标笛卡尔位姿
         * @param  [in] tool  工具坐标号，范围[0~14]
         * @param  [in] user  工件坐标号，范围[0~14]
         * @param  [in] vel  速度百分比，范围[0~100]
         * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
         * @param  [in] ovl  速度缩放因子，范围[0~100]
         * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm
         * @param  [in] lastFlag 是否为最后一个点，0-否，1-是
         * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
         * @return  错误码
         */
        public int NewSplinePoint(DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, float blendR, int lastFlag, int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            JointPos joint_pos = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            int errcode = GetInverseKin(0, desc_pos, config, ref joint_pos);
            if (errcode != 0)
            {
                log.LogError($"MoveL GetInverseKin failed rtn is {errcode}");
                return errcode;
            }

            errcode = NewSplinePoint(joint_pos, desc_pos, tool, user, vel, acc, ovl, blendR, lastFlag);
            return errcode;
        }

        /**
        * @brief UDP扩展轴与机器人关节运动同步运动 (重载函数 不需要输入笛卡尔位置)
        * @param  [in] joint_pos  目标关节位置,单位deg
        * @param  [in] tool  工具坐标号，范围[0~14]
        * @param  [in] user  工件坐标号，范围[0~14]
        * @param  [in] vel  速度百分比，范围[0~100]
        * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] epos  扩展轴位置，单位mm
        * @param  [in] blendT [-1.0]-运动到位(阻塞)，[0~500.0]-平滑时间(非阻塞)，单位ms
        * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos  位姿偏移量
        * @return  错误码
        */
        public int ExtAxisSyncMoveJ(JointPos joint_pos, int tool, int user, float vel, float acc, float ovl, ExaxisPos epos, float blendT, byte offset_flag, DescPose offset_pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            DescPose desc_pos = new DescPose(0, 0, 0, 0, 0, 0);
            int errcode = GetForwardKin(joint_pos, ref desc_pos);
            if (errcode != 0)
            {
                log.LogError($"MoveJ GetForwardKin failed rtn is{errcode}");
                return errcode;
            }
            errcode = ExtAxisSyncMoveJ(joint_pos, desc_pos, tool, user, vel, acc, ovl, epos, blendT, offset_flag, offset_pos);
            return errcode;
        }

        /**
      * @brief  UDP扩展轴与机器人直线运动同步运动 (重载函数 不需要输入关节位置)
      * @param  [in] desc_pos   目标笛卡尔位姿
      * @param  [in] tool  工具坐标号，范围[0~14]
      * @param  [in] user  工件坐标号，范围[0~14]
      * @param  [in] vel  速度百分比，范围[0~100]
      * @param  [in] acc  加速度百分比，范围[0~100],暂不开放
      * @param  [in] ovl  速度缩放因子，范围[0~100]
      * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm	 
      * @param  [in] epos  扩展轴位置，单位mm
      * @param  [in] offset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
      * @param  [in] offset_pos  位姿偏移量
      * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
      * @return  错误码
      */
        public int ExtAxisSyncMoveL(DescPose desc_pos, int tool, int user, float vel, float acc, float ovl, double blendR, ExaxisPos epos, int offset_flag, DescPose offset_pos, int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            JointPos joint_pos = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            int errcode = GetInverseKin(0, desc_pos, config, ref joint_pos);
            if (errcode != 0)
            {
                log.LogError($"ExtAxisSyncMoveL GetInverseKin failed rtn is {errcode}");
                return errcode;
            }

            errcode = ExtAxisSyncMoveL(joint_pos, desc_pos, tool, user, vel, acc, ovl, (float)blendR, epos, offset_flag, offset_pos);
            return errcode;
        }

        /**
        * @brief  UDP扩展轴与机器人圆弧运动同步运动 (重载函数 不需要输入关节位置)
        * @param  [in] desc_pos_p   路径点笛卡尔位姿
        * @param  [in] ptool  工具坐标号，范围[0~14]
        * @param  [in] puser  工件坐标号，范围[0~14]
        * @param  [in] pvel  速度百分比，范围[0~100]
        * @param  [in] pacc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] epos_p  中间点扩展轴位置，单位mm
        * @param  [in] poffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos_p  位姿偏移量
        * @param  [in] desc_pos_t   目标点笛卡尔位姿
        * @param  [in] ttool  工具坐标号，范围[0~14]
        * @param  [in] tuser  工件坐标号，范围[0~14]
        * @param  [in] tvel  速度百分比，范围[0~100]
        * @param  [in] tacc  加速度百分比，范围[0~100],暂不开放
        * @param  [in] epos_t  扩展轴位置，单位mm
        * @param  [in] toffset_flag  0-不偏移，1-基坐标系/工件坐标系下偏移，2-工具坐标系下偏移
        * @param  [in] offset_pos_t  位姿偏移量	 
        * @param  [in] ovl  速度缩放因子，范围[0~100]
        * @param  [in] blendR [-1.0]-运动到位(阻塞)，[0~1000.0]-平滑半径(非阻塞)，单位mm	
        * @param  [in] config 逆解关节空间配置，[-1]-参考当前关节位置解算，[0~7]-依据特定关节空间配置求解
        * @return  错误码
        */
        public int ExtAxisSyncMoveC(DescPose desc_pos_p, int ptool, int puser, float pvel, float pacc, ExaxisPos epos_p, int poffset_flag, DescPose offset_pos_p, DescPose desc_pos_t, int ttool, int tuser, float tvel, float tacc, ExaxisPos epos_t, int toffset_flag, DescPose offset_pos_t, float ovl, float blendR, int config)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            JointPos joint_pos_p = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            int errcode = GetInverseKin(0, desc_pos_p, config, ref joint_pos_p);
            JointPos joint_pos_t = new JointPos(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
            errcode = GetInverseKin(0, desc_pos_t, config, ref joint_pos_t);
            if (errcode != 0)
            {
                log.LogError($"ExtAxisSyncMoveL GetInverseKin failed rtn is {errcode}");
                return errcode;
            }


            errcode = ExtAxisSyncMoveC(joint_pos_p, desc_pos_p, ptool, puser, pvel, pacc, epos_p, poffset_flag, offset_pos_p, joint_pos_t, desc_pos_t, ttool, tuser, tvel, tacc, epos_t, toffset_flag, offset_pos_t, ovl, blendR);
            return errcode;
        }

        /**
        * @brief 设置扩展轴与机器人同步运动策略
        * @param [in] strategy 策略；0-以机器人为主；1-扩展轴与机器人同步
        * @return 错误码
        */
        public int SetExAxisRobotPlan(int strategy)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {

                int rtn = proxy.SetExAxisRobotPlan(strategy);
                if (log != null)
                {
                    log.LogInfo($"SetExAxisRobotPlan: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception");
                    }
                    return g_sock_com_err;
                }
                else
                {
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
        }

        /**
        * @brief  获取从站板卡参数
        * @param [out] type  0-Ethercat，1-CClink, 3-Ethercat, 4-EIP
        * @param [out] version  协议版本
        * @param [out] connState  0-未连接 1-已连接
        * @return 错误码
        */
        public int GetFieldBusConfig(ref int type, ref int version, ref int connState)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetFieldBusConfig();
                int rtn = (int)result[0];
                if (rtn == 0)
                {
                    type = (int)(int)result[2];
                    version = (int)(int)result[3];
                    connState = (int)(int)result[4];
                }
                if (log != null)
                {
                    log.LogInfo($"GetFieldBusConfig: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  写入从站DO
         * @param [in] DOIndex DO编号
         * @param [in] wirteNum 写入数量
         * @param [in] status 写入数值数组（最多8个）
         * @return 错误码
         */
        public int FieldBusSlaveWriteDO(int DOIndex, int wirteNum, int[] status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
              
                int rtn = proxy.FieldBusSlaveWriteDO(DOIndex, wirteNum, status);

                if (log != null)
                {
                    log.LogInfo($"FieldBusSlaveWriteDO: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  写入从站AO
         * @param [in] AOIndex AO编号
         * @param [in] wirteNum 写入数量
         * @param [in] status 写入数值数组（最多8个）,AO0~AO15为整型，AO16~AO31为浮点
         * @return 错误码
         */
        public int FieldBusSlaveWriteAO(int AOIndex, int wirteNum, double[] status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {

                int rtn = proxy.FieldBusSlaveWriteAO(AOIndex, wirteNum, status);

                if (log != null)
                {
                    log.LogInfo($"FieldBusSlaveWriteAO: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  读取从站DI
         * @param [in] DOIndex DI编号
         * @param [in] readNum 读取数量
         * @param [out] status 读取数值数组（最多8个）
         * @return 错误码
         */
        public int FieldBusSlaveReadDI(int DOIndex, int readNum, ref int[] status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.FieldBusSlaveReadDI(DOIndex, readNum);
                int rtn = (int)result[0];
                if (rtn == 0)
                {
                    for (int i = 0; i < readNum; i++)
                    {
                        status[i] = (int)(int)result[i + 1];
                    }
                }
                if (log != null)
                {
                    log.LogInfo($"FieldBusSlaveReadDI: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  读取从站AI
         * @param [in] AIIndex AI编号
         * @param [in] readNum 读取数量
         * @param [out] status 读取数值数组（最多8个）
         * @return 错误码
         */
        public int FieldBusSlaveReadAI(int AIIndex, int readNum, ref double[] status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.FieldBusSlaveReadAI(AIIndex, readNum);
                int rtn = (int)result[0];
                if (rtn == 0)
                {
                    for (int i = 0; i < readNum; i++)
                    {
                        status[i] = (double)result[i + 1];
                    }
                }
                if (log != null)
                {
                    log.LogInfo($"FieldBusSlaveReadAI: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待扩展DI输入
         * @param [in] DIIndex DI编号
         * @param [in] status 0-低电平；1-高电平
         * @param [in] waitMs 最大等待时间(ms)
         * @return 错误码
         */
        public int FieldBusSlaveWaitDI(int DIIndex, int status, int waitMs)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.FieldBusSlaveWaitDI(DIIndex, status, waitMs);

                if (log != null)
                {
                    log.LogInfo($"FieldBusSlaveWaitDI: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待扩展AI输入
         * @param [in] AIIndex AI编号
         * @param [in] waitType 0-大于；1-小于
         * @param [in] value AI值
         * @param [in] waitMs 最大等待时间(ms)
         * @return 错误码
         */
        public int FieldBusSlaveWaitAI(int AIIndex, int waitType, double value, int waitMs)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.FieldBusSlaveWaitAI(AIIndex, waitType, value, waitMs);

                if (log != null)
                {
                    log.LogInfo($"FieldBusSlaveWaitAI: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 控制阵列式吸盘
         * @param [in] slaveID 从站号
         * @param [in] len 长度
         * @param [in] ctrlValue 控制值数组
         * @return 错误码
         */
        public int SetSuckerCtrl(int slaveID, int len, int[] ctrlValue)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
     
                int rtn = proxy.SetSuckerCtrl(slaveID, len, ctrlValue);

                if (log != null)
                {
                    log.LogInfo($"SetSuckerCtrl: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取阵列式吸盘状态
         * @param [in] slaveID 从站号
         * @param [out] state 吸附状态
         * @param [out] pressValue 当前真空度(kpa)
         * @param [out] error 错误码
         * @return 错误码
         */
        public int GetSuckerState(int slaveID, ref int state, ref int pressValue, ref int error)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetSuckerState(slaveID);
                int rtn = (int)result[0];
                if (rtn == 0)
                {
                    state = (int)(int)result[1];
                    pressValue = (int)result[2];
                    error = (int)result[3];
                }
                if (log != null)
                {
                    log.LogInfo($"GetSuckerState: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待吸盘状态
         * @param [in] slaveID 从站号
         * @param [in] state 目标状态（0-释放 1-吸附成功 2-未吸附 3-脱离）
         * @param [in] ms 最大等待时间(ms)
         * @return 错误码
         */
        public int WaitSuckerState(int slaveID, int state, int ms)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WaitSuckerState(slaveID, state, ms);

                if (log != null)
                {
                    log.LogInfo($"WaitSuckerState: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 上传Lua文件
        * @param [in] filePath 本地lua文件路径名
        * @return 错误码
        */
        public int OpenLuaUpload(string filePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            /* 上传 */
            int errcode = FileUpLoad(11, filePath);
            if (errcode == 0)
            {
   
                /* 提取文件名称 */
                int pos = filePath.LastIndexOfAny(new char[] { '/', '\\' });
                if (pos == -1)
                {
             
                    log.LogInfo("format of path is wrong, should be like /home/fd/xxx.lua");
                    return (int)RobotError.ERR_UPLOAD_FILE_NOT_FOUND;
                }
                string filename = filePath.Substring(pos + 1);

                object[] result = proxy.CtrlOpenLuaUpLoadCheck(filename);
                int rtn = (int)result[0];
                if (rtn == 0)
                {
                    log.LogInfo("file name is: [{0}]", filename);
            
                    errcode = (int)result[0];
                    string res_str = (string)result[1];
                    log.LogInfo("lua format, error code is: {0}, {1}", errcode.ToString());
                    if (errcode != 0)
                    {
                        log.LogInfo("lua format error.,error code is: {0}, {1}", errcode.ToString());
                    }

                    return errcode;
                }
                else
                {
                    log.LogInfo("execute CtrlOpenLuaUpLoadCheck fail.");
      
                    return (int)RobotError.ERR_RPC_ERROR;
                }
            }
            else
            {
                log.LogInfo("upload file fail. errcode is: {0}.", errcode.ToString());
            }

            return errcode;
        }

        /**
        * @brief 设置拖动开启前负载力检测
        * @param [in] flag 0-关闭；1-开启
        * @return 错误码
*/
        public int SetTorqueDetectionSwitch(int flag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetTorqueDetectionSwitch(flag);

                if (log != null)
                {
                    log.LogInfo($"WaitSuckerState: {rtn}");
                }
                return rtn;
            }
            catch(Exception ex)
            {
                if (log != null)
                {
                    log.LogError("RPC exception" + ex.ToString());
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
  
        }

        /**
        * @brief 激光外设打开关闭函数
        * @param [in] OnOff 0-关闭 1-打开
        * @param [in] weldId 焊缝ID 默认为0
        * @return 错误码
        */
        public int LaserTrackingLaserOnOff(int OnOff, int weldId = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserTrackingLaserOnOff(OnOff, weldId);
    
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingLaserOnOff: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光跟踪开始结束函数
         * @param [in] OnOff 0-结束 1-开始
         * @param [in] coordId 激光外设工具坐标系编号
         * @return 错误码
         */
        public int LaserTrackingTrackOnOff(int OnOff, int coordId)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserTrackingTrackOnOff(OnOff, coordId);
    
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingTrackOnOff: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光寻位-固定反向
         * @param [in] direction 0-x+ 1-x- 2-y+ 3-y- 4-z+ 5-z-
         * @param [in] vel 速度 单位%
         * @param [in] distance 最大寻位距离 单位mm
         * @param [in] timeout 寻位超时时间 单位ms
         * @param [in] posSensorNum 激光标定的工具坐标编号
         * @return 错误码
         */
        public int LaserTrackingSearchStart_xyz(int direction, int vel, int distance, int timeout, int posSensorNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserTrackingSearchStart_xyz(direction, vel, distance, timeout, posSensorNum);
     
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingSearchStart_xyz: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光寻位-任意方向
         * @param [in] directionPoint 寻位输入的点的xyz坐标
         * @param [in] vel 速度 单位%
         * @param [in] distance 最大寻位距离 单位mm
         * @param [in] timeout 寻位超时时间 单位ms
         * @param [in] posSensorNum 激光标定的工具坐标编号
         * @return 错误码
         */
        public int LaserTrackingSearchStart_point(DescTran directionPoint, int vel, int distance, int timeout, int posSensorNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserTrackingSearchStart_point(6, vel, distance, timeout, posSensorNum, directionPoint.x, directionPoint.y, directionPoint.z);
       
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingSearchStart_point: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光IP配置
         * @param [in] ip 激光外设的ip地址
         * @param [in] port 激光外设的端口号
         * @return 错误码
         */
        public int LaserTrackingSensorConfig(string ip, int port)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserTrackingSensorConfig(ip, port);
        
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingSensorConfig: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光外设采样周期配置
         * @param [in] period 激光外设采样周期 单位ms
         * @return 错误码
         */
        public int LaserTrackingSensorSamplePeriod(int period)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserTrackingSensorSamplePeriod(period);
           
                if (log != null)
                {
                    log.LogInfo($"LaserTrackingSensorSamplePeriod: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光外设驱动加载
         * @param [in] type 激光外设驱动的协议类型 101-睿牛 102-创想 103-全视 104-同舟 105-奥太
         * @return 错误码
         */
        public int LoadPosSensorDriver(int type)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LoadPosSensorDriver(type);
     
                if (log != null)
                {
                    log.LogInfo($"LoadPosSensorDriver: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光外设驱动卸载
         * @return 错误码
         */
        public int UnLoadPosSensorDriver()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.UnLoadPosSensorDriver();
   
                if (log != null)
                {
                    log.LogInfo($"UnLoadPosSensorDriver: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊缝轨迹记录
         * @param [in] status 0-停止记录 1-实时跟踪  2-开始记录
         * @param [in] delayTime 延时时间 单位ms
         * @return 错误码
         */
        public int LaserSensorRecord1(int status, int delayTime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserSensorRecord1(status, delayTime);
     
                if (log != null)
                {
                    log.LogInfo($"LaserSensorRecord1: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊缝轨迹复现
         * @param [in] delayTime 延时时间 单位ms
         * @param [in] speed 速度 单位%
         * @return 错误码
         */
        public int LaserSensorReplay(int delayTime, double speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.LaserSensorReplay(3, delayTime, speed);
      
                if (log != null)
                {
                    log.LogInfo($"LaserSensorReplay: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光跟踪复现
         * @return 错误码
         */
        public int MoveLTR()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.MoveLTR(0);
          
                if (log != null)
                {
                    log.LogInfo($"MoveLTR: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊缝轨迹复现
         * @param [in] delayMode 模式 0-延时时间 1-延时距离
         * @param [in] delayTime 延时时间 单位ms
         * @param [in] delayDisExAxisNum 扩展轴编号
         * @param [in] delayDis 延时距离 单位mm
         * @param [in] sensitivePara 补偿灵敏系数
         * @param [in] speed 速度 单位%
         * @return 错误码
         */
        //public int LaserSensorRecordandReplay(int delayMode, int delayTime, int delayDisExAxisNum, double delayDis, double sensitivePara, double speed)
        //{
        //    if (IsSockComError())
        //    {
        //        return g_sock_com_err;
        //    }
        //    try
        //    {
        //        int rtn = proxy.LaserSensorRecordandReplay(4, delayMode, delayTime, delayDisExAxisNum, delayDis, sensitivePara, speed);
       
        //        if (log != null)
        //        {
        //            log.LogInfo($"LaserSensorRecordandReplay: {rtn}");
        //        }
        //        return rtn;
        //    }
        //    catch
        //    {
        //        if (log != null)
        //        {
        //            log.LogError("RPC exception");
        //        }
        //        return (int)RobotError.ERR_RPC_ERROR;
        //    }
        //}

        /**
         * @brief 运动到焊缝记录的起点
         * @param [in] moveType 0-PTP 1-LIN
         * @param [in] ovl 速度 单位%
         * @return 错误码
         */
        public int MoveToLaserRecordStart(int moveType, double ovl)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.MoveToLaserRecordStart(moveType, ovl);

                if (log != null)
                {
                    log.LogInfo($"MoveToLaserRecordStart: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
 * @brief 运动到焊缝记录的终点
 * @param [in] moveType 0-PTP 1-LIN
 * @param [in] ovl 速度 单位%
 * @return 错误码
 */
        public int MoveToLaserRecordEnd(int moveType, double ovl)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.MoveToLaserRecordEnd(moveType, ovl);

                if (log != null)
                {
                    log.LogInfo($"MoveToLaserRecordEnd: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
     
        /// <summary>
        /// 运动到激光传感器寻位点
        /// </summary>
        /// <param name="moveFlag">运动类型：0-PTP；1-LIN</param>
        /// <param name="ovl">速度缩放因子，0-100</param>
        /// <param name="dataFlag">焊缝缓存数据选择：0-执行规划数据；1-执行记录数据</param>
        /// <param name="plateType">板材类型：0-波纹板；1-瓦楞板；2-围栏板；3-油桶；4-波纹甲壳钢</param>
        /// <param name="trackOffectType">激光传感器偏移类型：0-不偏移；1-基坐标系偏移；2-工具坐标系偏移；3-激光传感器原始数据偏移</param>
        /// <param name="offset">偏移量</param>
        /// <returns>错误码</returns>
        public int MoveToLaserSeamPos(int moveFlag, double ovl, int dataFlag, int plateType, int trackOffectType, DescPose offset)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] moveLParams = new object[11];
                moveLParams[0] = moveFlag;  // 关键修改1：float->double
                moveLParams[1] = ovl;
                moveLParams[2] = dataFlag;
                moveLParams[3] = plateType;
                moveLParams[4] = trackOffectType;
                moveLParams[5] = offset.tran.x;
                moveLParams[6] = offset.tran.y;
                moveLParams[7] = offset.tran.z;
                moveLParams[8] = offset.rpy.rx;
                moveLParams[9] = offset.rpy.ry;
                moveLParams[10] = offset.rpy.rz;

                // 调用RPC服务
                int rtn = proxy.MoveToLaserSeamPos(moveLParams);

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute MoveToLaserSeamPos fail: {rtn}");
                    }
                    else
                    {
                        log.LogInfo($"MoveToLaserSeamPos executed successfully: {rtn}");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in MoveToLaserSeamPos: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 获取激光传感器寻位点坐标信息
        /// </summary>
        /// <param name="trackOffectType">激光传感器偏移类型：0-不偏移；1-基坐标系偏移；2-工具坐标系偏移；3-激光传感器原始数据偏移</param>
        /// <param name="offset">偏移量</param>
        /// <param name="jPos">关节位置[°]</param>
        /// <param name="descPos">笛卡尔位置[mm]</param>
        /// <param name="tool">工具坐标系</param>
        /// <param name="user">工件坐标系</param>
        /// <param name="exaxis">扩展轴位置[mm]</param>
        /// <returns>错误码</returns>
        public int GetLaserSeamPos(int trackOffectType, DescPose offset, ref JointPos jPos, ref DescPose descPos, ref int tool, ref int user, ref ExaxisPos exaxis)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            jPos = new JointPos(0,0,0,0,0,0); // 传入已初始化的数组
            descPos = new DescPose(0,0,0,0,0,0);

            exaxis = new ExaxisPos(0, 0, 0, 0);
            try
            {
                // 创建参数数组
                object[] getLaserSeamPosParams = new object[7];
                getLaserSeamPosParams[0] = trackOffectType;
                getLaserSeamPosParams[1] = offset.tran.x;
                getLaserSeamPosParams[2] = offset.tran.y;
                getLaserSeamPosParams[3] = offset.tran.z;
                getLaserSeamPosParams[4] = offset.rpy.rx;
                getLaserSeamPosParams[5] = offset.rpy.ry;
                getLaserSeamPosParams[6] = offset.rpy.rz;

                // 调用RPC服务
                object[] result = proxy.GetLaserSeamPos(getLaserSeamPosParams);
                int rtn = (int)result[0];

                if (rtn == 0)
                {
                    string res_str = (string)result[1];
                    log.LogInfo("GetLaserSeamPos response: {0}", res_str);
                                // 解析返回的参数字符串
                    string[] parS = res_str.Split(',');
                    Console.WriteLine("parS[0]::::::" + parS[0]);
                    //if (parS.Length != 20)
                    //{
                    //    log.LogError("Get SeamPos Point size fail, expected 20 but got {0}", parS.Length.ToString());
                    //    return -1;
                    //}

                    // 解析关节位置
                    jPos.jPos[0] = Convert.ToDouble(parS[0]);
                    jPos.jPos[1] = Convert.ToDouble(parS[1]);
                    jPos.jPos[2] = Convert.ToDouble(parS[2]);
                    jPos.jPos[3] = Convert.ToDouble(parS[3]);
                    jPos.jPos[4] = Convert.ToDouble(parS[4]);
                    jPos.jPos[5] = Convert.ToDouble(parS[5]);

                    // 解析笛卡尔位置
                    descPos.tran.x = Convert.ToDouble(parS[6]);
                    descPos.tran.y = Convert.ToDouble(parS[7]);
                    descPos.tran.z = Convert.ToDouble(parS[8]);
                    descPos.rpy.rx = Convert.ToDouble(parS[9]);
                    descPos.rpy.ry = Convert.ToDouble(parS[10]);
                    descPos.rpy.rz = Convert.ToDouble(parS[11]);

                    // 解析工具和工件坐标系
                    tool = Convert.ToInt32(parS[12]);
                    user = Convert.ToInt32(parS[13]);

                    // 解析扩展轴位置（跳过14、15，从16开始）
                    exaxis.ePos[0] = Convert.ToDouble(parS[16]);
                    exaxis.ePos[1] = Convert.ToDouble(parS[17]);
                    exaxis.ePos[2] = Convert.ToDouble(parS[18]);
                    exaxis.ePos[3] = Convert.ToDouble(parS[19]);
                }
                else
                {
                    log.LogError("Execute GetLaserSeamPos fail, error code is: {0}", rtn.ToString());
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError("RPC exception in GetLaserSeamPos: {0}", ex.Message);
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 阻抗启停控制
        * @param [in] status 0：关闭；1-开启
        * @param [in] workSpace 0-关节空间；1-迪卡尔空间
        * @param [in] forceThreshold 触发力阈值(N)
        * @param [in] m 质量参数
        * @param [in] b 阻尼参数
        * @param [in] k 刚度参数
        * @param [in] maxV 最大线速度(mm/s)
        * @param [in] maxVA 最大线加速度(mm/s2)
        * @param [in] maxW 最大角速度(°/s)
        * @param [in] maxWA 最大角加速度(°/s2)
        * @return 错误码
        */
        public int ImpedanceControlStartStop(int status, int workSpace, double[] forceThreshold,
                                    double[] m, double[] b, double[] k,
                                    double maxV, double maxVA, double maxW, double maxWA)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                // 创建参数数组
                object[] impedanceParams = new object[30];
                impedanceParams[0] = status;
                impedanceParams[1] = workSpace;

                // 添加forceThreshold数组的6个元素
                for (int i = 0; i < 6; i++)
                {
                    impedanceParams[2 + i] = forceThreshold[i];
                }

                // 添加m数组的6个元素
                for (int i = 0; i < 6; i++)
                {
                    impedanceParams[8 + i] = m[i];
                }

                // 添加b数组的6个元素
                for (int i = 0; i < 6; i++)
                {
                    impedanceParams[14 + i] = b[i];
                }

                // 添加k数组的6个元素
                for (int i = 0; i < 6; i++)
                {
                    impedanceParams[20 + i] = k[i];
                }
                impedanceParams[26] = maxV;
                impedanceParams[27] = maxVA;
                impedanceParams[28] = maxW;
                impedanceParams[29] = maxWA;
                int rtn = proxy.ImpedanceControlStartStop(impedanceParams);

                // 日志记录
                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute ImpedanceControlStartStop fail: {rtn}");
                    }
                    else
                    {
                        log.LogInfo($"ImpedanceControlStartStop executed successfully: {rtn}");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in ImpedanceControlStartStop: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 根据编号获取工具坐标系
        * @param [in] id 工具坐标系编号
		* @param [out] coord 坐标系数值
		* @param [out] type 工具类型 0-工具；1-传感器
		* @param [out] install 安装位置 0-机器人末端；1-机器人外部
		* @param [out] toolID 工具ID
		* @param [out] loadNo 负载编号
        * @return 错误码
        */
        public int GetToolCoordWithID(int id, ref DescPose coord, ref int type, ref int install, ref int toolID, ref int loadNo)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (id < 0 || id > 14)
            {
                return (int)RobotError.ERR_PARAM_VALUE;
            }

            try
            {
                object[] result = proxy.GetToolCoordWithID(id);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetToolCoordWithID fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    coord.tran.x = (double)result[1];
                    coord.tran.y = (double)result[2];
                    coord.tran.z = (double)result[3];
                    coord.rpy.rx = (double)result[4];
                    coord.rpy.ry = (double)result[5];
                    coord.rpy.rz = (double)result[6];

                    if (result.Length >= 11)
                    {
                        type = (int)result[7];
                        install = (int)result[8];
                        toolID = (int)result[9];
                        loadNo = (int)result[10];
                    }

                    if (log != null)
                    {
                        log.LogInfo($"GetToolCoordWithID executed successfully: {errcode}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetToolCoordWithID: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

		/**
		* @brief 根据编号获取工件坐标系
		* @param [in] id 工件坐标系编号
		* @param [out] coord 坐标系数值
		* @param [out] refFrame 参考坐标系
		* @return 错误码
		*/
        public int GetWObjCoordWithID(int id, ref DescPose coord, ref int refFrame)
        {
            if (id < 0 || id > 14)
            {
                return (int)RobotError.ERR_PARAM_VALUE;
            }

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetWObjCoordWithID(id);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetWObjCoordWithID fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    coord.tran.x = (double)result[1];
                    coord.tran.y = (double)result[2];
                    coord.tran.z = (double)result[3];
                    coord.rpy.rx = (double)result[4];
                    coord.rpy.ry = (double)result[5];
                    coord.rpy.rz = (double)result[6];

                    if (result.Length >= 8)
                    {
                        refFrame = (int)result[7];
                    }

                    if (log != null)
                    {
                        log.LogInfo($"GetWObjCoordWithID executed successfully: {errcode}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetWObjCoordWithID: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
		/**
		* @brief 根据编号获取外部工具坐标系
		* @param [in] index 外部工具坐标系编号，20-39对应外部工具坐标系0-19
		* @param [out] coor d 坐标系数值
		* @param [out] tcoord 机器人末端安装工件坐标系位姿
		* @return 错误码
		*/
        public int GetExToolCoordWithID(int id, ref DescPose coord, ref DescPose tcoord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetExToolCoordWithID(id);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetExToolCoordWithID fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    coord.tran.x = (double)result[1];
                    coord.tran.y = (double)result[2];
                    coord.tran.z = (double)result[3];
                    coord.rpy.rx = (double)result[4];
                    coord.rpy.ry = (double)result[5];
                    coord.rpy.rz = (double)result[6];

                    if (result.Length >= 13)
                    {
                        tcoord.tran.x = (double)result[7];
                        tcoord.tran.y = (double)result[8];
                        tcoord.tran.z = (double)result[9];
                        tcoord.rpy.rx = (double)result[10];
                        tcoord.rpy.ry = (double)result[11];
                        tcoord.rpy.rz = (double)result[12];
                    }

                    if (log != null)
                    {
                        log.LogInfo($"GetExToolCoordWithID executed successfully: {errcode}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetExToolCoordWithID: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


		/**
		* @brief 根据编号获取扩展轴坐标系
		* @param [in] index 外部工具坐标系编号
		* @param [out] coord 坐标系数值
		* @param [out] axisCoordNum 扩展轴号；bit0-bit3对应扩展轴1-扩展轴4；如axisCoordNum值为3,对应应用扩展轴[1，2]
		* @param [out] calibFlag 标定标志；0-未标定；1-已标定
		* @return 错误码
		*/
        public int GetExAxisCoordWithID(int id, ref DescPose coord, ref int axisCoordNum, ref int calibFlag)
        {
            if (id < 0 || id > 4)
            {
                return (int)RobotError.ERR_PARAM_VALUE;
            }

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetExAxisCoordWithID(id);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetExAxisCoordWithID fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    coord.tran.x = (double)result[1];
                    coord.tran.y = (double)result[2];
                    coord.tran.z = (double)result[3];
                    coord.rpy.rx = (double)result[4];
                    coord.rpy.ry = (double)result[5];
                    coord.rpy.rz = (double)result[6];

                    if (result.Length >= 9)
                    {
                        axisCoordNum = (int)result[7];
                        calibFlag = (int)result[8];
                    }

                    if (log != null)
                    {
                        log.LogInfo($"GetExAxisCoordWithID executed successfully: {errcode}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetExAxisCoordWithID: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 根据编号获取负载质量及质心
        /// </summary>
        public int GetTargetPayloadWithID(int id, ref double weight, ref DescTran cog)
        {
            if (id < 0 || id > 19)
            {
                return 4;
            }

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                //object[] param = new object[1];
                //param[0] = id;

                object[] result = proxy.GetTargetPayloadWithID(id);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetTargetPayloadWithID fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    weight = (double)result[1];
                    cog.x = (double)result[2];
                    cog.y = (double)result[3];
                    cog.z = (double)result[4];

                    if (log != null)
                    {
                        log.LogInfo($"GetTargetPayloadWithID executed successfully: {errcode}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetTargetPayloadWithID: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 获取当前工具坐标系
        /// </summary>
        public int GetCurToolCoord(ref DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                coord.tran.x = robot_state_pkg.toolCoord[0];
                coord.tran.y = robot_state_pkg.toolCoord[1];
                coord.tran.z = robot_state_pkg.toolCoord[2];
                coord.rpy.rx = robot_state_pkg.toolCoord[3];
                coord.rpy.ry = robot_state_pkg.toolCoord[4];
                coord.rpy.rz = robot_state_pkg.toolCoord[5];

                if (log != null)
                {
                    log.LogInfo($"GetCurToolCoord: {coord.tran.x}, {coord.tran.y}, {coord.tran.z}, {coord.rpy.rx}, {coord.rpy.ry}, {coord.rpy.rz}");
                }
            }

            return g_sock_com_err;
        }

        /// <summary>
        /// 获取当前工件坐标系
        /// </summary>
        public int GetCurWObjCoord(ref DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                coord.tran.x = robot_state_pkg.wobjCoord[0];
                coord.tran.y = robot_state_pkg.wobjCoord[1];
                coord.tran.z = robot_state_pkg.wobjCoord[2];
                coord.rpy.rx = robot_state_pkg.wobjCoord[3];
                coord.rpy.ry = robot_state_pkg.wobjCoord[4];
                coord.rpy.rz = robot_state_pkg.wobjCoord[5];

                if (log != null)
                {
                    log.LogInfo($"GetCurWObjCoord: {coord.tran.x}, {coord.tran.y}, {coord.tran.z}, {coord.rpy.rx}, {coord.rpy.ry}, {coord.rpy.rz}");
                }
            }

            return g_sock_com_err;
        }

        /// <summary>
        /// 获取当前外部工具坐标系
        /// </summary>
        public int GetCurExToolCoord(ref DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                coord.tran.x = robot_state_pkg.extoolCoord[0];
                coord.tran.y = robot_state_pkg.extoolCoord[1];
                coord.tran.z = robot_state_pkg.extoolCoord[2];
                coord.rpy.rx = robot_state_pkg.extoolCoord[3];
                coord.rpy.ry = robot_state_pkg.extoolCoord[4];
                coord.rpy.rz = robot_state_pkg.extoolCoord[5];

                if (log != null)
                {
                    log.LogInfo($"GetCurExToolCoord: {coord.tran.x}, {coord.tran.y}, {coord.tran.z}, {coord.rpy.rx}, {coord.rpy.ry}, {coord.rpy.rz}");
                }
            }

            return g_sock_com_err;
        }

        /// <summary>
        /// 获取当前扩展轴坐标系
        /// </summary>
        public int GetCurExAxisCoord(ref DescPose coord)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (g_sock_com_err == (int)RobotError.ERR_SUCCESS)
            {
                coord.tran.x = robot_state_pkg.exAxisCoord[0];
                coord.tran.y = robot_state_pkg.exAxisCoord[1];
                coord.tran.z = robot_state_pkg.exAxisCoord[2];
                coord.rpy.rx = robot_state_pkg.exAxisCoord[3];
                coord.rpy.ry = robot_state_pkg.exAxisCoord[4];
                coord.rpy.rz = robot_state_pkg.exAxisCoord[5];

                if (log != null)
                {
                    log.LogInfo($"GetCurExAxisCoord: {coord.tran.x}, {coord.tran.y}, {coord.tran.z}, {coord.rpy.rx}, {coord.rpy.ry}, {coord.rpy.rz}");
                }
            }

            return g_sock_com_err;
        }


        /// <summary>
        /// 设置自定义摆动参数
        /// </summary>
        /// <param name="id">自定义摆动编号：0-2</param>
        /// <param name="pointNum">摆动点位个数 0-10</param>
        /// <param name="points">移动端点数据x,y,z</param>
        /// <param name="stayTimes">摆动停留时间ms</param>
        /// <param name="frequency">摆动频率 Hz</param>
        /// <param name="incStayType">等待模式：0-周期不包含等待时间；1-周期包含等待时间</param>
        /// <param name="stationary">摆动位置等待：0-等待时间内继续运动；1-等待时间内位置静止</param>
        /// <returns>错误码</returns>
        public int CustomWeaveSetPara(int id, int pointNum, DescTran[] points, double[] stayTimes, double frequency, int incStayType, int stationary)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (id < 0 || id > 2)
            {
                return 4;
            }

            if (pointNum < 0 || pointNum > 10)
            {
                return 4;
            }

            try
            {
                object[] param = new object[45]; // 总共45个参数

                param[0] = id;
                param[1] = pointNum;

                // 填充点位数据
                for (int i = 0; i < 10; i++)
                {
                    if (i < pointNum)
                    {
                        param[i * 3 + 2] = points[i].x;
                        param[i * 3 + 3] = points[i].y;
                        param[i * 3 + 4] = points[i].z;
                    }
                    else
                    {
                        // 未使用的点位填充默认值
                        param[i * 3 + 2] = 0.0;
                        param[i * 3 + 3] = 0.0;
                        param[i * 3 + 4] = 0.0;
                    }
                }

                // 填充停留时间
                for (int i = 0; i < 10; i++)
                {
                    if (i < pointNum)
                    {
                        param[i + 32] = stayTimes[i];
                    }
                    else
                    {
                        // 未使用的停留时间填充默认值
                        param[i + 32] = 0.0;
                    }
                }

                param[42] = frequency;
                param[43] = incStayType;
                param[44] = stationary;

                int rtn = proxy.CustomWeaveSetPara(param);

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute CustomWeaveSetPara fail: {rtn}");
                    }
                    else
                    {
                        log.LogInfo($"CustomWeaveSetPara executed successfully: {rtn}");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in CustomWeaveSetPara: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 获取自定义摆动参数
        /// </summary>
        /// <param name="id">自定义摆动编号：0-2</param>
        /// <param name="pointNum">摆动点位个数 0-10</param>
        /// <param name="points">移动端点数据x,y,z</param>
        /// <param name="stayTimes">摆动停留时间ms</param>
        /// <param name="frequency">摆动频率 Hz</param>
        /// <param name="incStayType">等待模式：0-周期不包含等待时间；1-周期包含等待时间</param>
        /// <param name="stationary">摆动位置等待：0-等待时间内继续运动；1-等待时间内位置静止</param>
        /// <returns>错误码</returns>
        public int CustomWeaveGetPara(int id, ref int pointNum, ref DescTran[] points, ref double[] stayTimes, ref double frequency, ref int incStayType, ref int stationary)
        {
            if (id < 0 || id > 2)
            {
                return 4;
            }

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] param = new object[1];
                param[0] = id;

                object[] result = proxy.CustomWeaveGetPara(id);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute CustomWeaveGetPara fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    string rtnStr = (string)result[1];
                    string[] parS = rtnStr.Split(',');

                    if (parS.Length != 44)
                    {
                        if (log != null)
                        {
                            log.LogError("CustomWeaveGetPara size fail");
                        }
                        return -1;
                    }

                    pointNum = int.Parse(parS[0]);

                    // 初始化数组
                    points = new DescTran[10];
                    stayTimes = new double[10];

                    for (int i = 0; i < 10; i++)
                    {
                        points[i] = new DescTran();
                        points[i].x = double.Parse(parS[i * 3 + 1]);
                        points[i].y = double.Parse(parS[i * 3 + 2]);
                        points[i].z = double.Parse(parS[i * 3 + 3]);

                        stayTimes[i] = double.Parse(parS[i + 31]);
                    }

                    frequency = double.Parse(parS[41]);
                    incStayType = int.Parse(parS[42]);
                    stationary = int.Parse(parS[43]);

                    if (log != null)
                    {
                        log.LogInfo($"CustomWeaveGetPara executed successfully: {errcode}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in CustomWeaveGetPara: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 机器人操作系统升级(LA控制箱)
        /// </summary>
        /// <param name="filePath">操作系统升级包全路径</param>
        /// <returns>错误码</returns>
        public int KernelUpgrade(string filePath)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int errcode = FileUpLoad(6, filePath);
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"KernelUpgrade fail. errcode is: {errcode}");
                    }
                    return errcode;
                }

                if (log != null)
                {
                    log.LogInfo("Kernel Upload success!");
                }
          
                errcode = proxy.KernelUpgrade();
      
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute KernelUpgrade fail: {errcode}");
                    }
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in KernelUpgrade: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 获取机器人操作系统升级结果(LA控制箱)
        /// </summary>
        /// <param name="result">升级结果：0:成功；-1:失败</param>
        /// <returns>错误码</returns>
        public int GetKernelUpgradeResult(ref int result)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
       
                object[] resultT = proxy.GetKernelUpgradeResult();

                int errcode = (int)resultT[0];
                if (errcode == 0)
                {
                    result = (int)resultT[1];

                    if (log != null)
                    {
                        log.LogInfo($"GetKernelUpgradeResult executed successfully: {errcode}");
                    }
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetKernelUpgradeResult fail: {errcode}");
                    }
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetKernelUpgradeResult: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 关节扭矩传感器灵敏度标定功能开启
        * @param [in] status 0-关闭；1-开启
        * @return  错误码
        */
        public int JointSensitivityEnable(int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {

                object[] param = new object[1];
                param[0] = status;
                int rtn = proxy.JointSensitivityEnable(param);

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute JointSensitivityEnable fail: {rtn}");
                    }
                    else
                    {
                        log.LogInfo($"JointSensitivityEnable executed successfully: {rtn}");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in JointSensitivityEnable: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取关节扭矩传感器灵敏度标定结果
        * @param [out] calibResult j1~j6关节灵敏度[0-1]
        * @param [out] linearity j1~j6关节线性度[0-1]
        * @return 错误码
        */
        public int JointSensitivityCalibration(ref double[] calibResult, ref double[] linearity)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.JointSensitivityCalibration();

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute JointSensitivityCalibration fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    // 初始化灵敏度数组
                    calibResult = new double[6];
                    calibResult[0] = (double)result[1];
                    calibResult[1] = (double)result[2];
                    calibResult[2] = (double)result[3];
                    calibResult[3] = (double)result[4];
                    calibResult[4] = (double)result[5];
                    calibResult[5] = (double)result[6];

                    // 初始化线性度数组
                    linearity = new double[6];
                    linearity[0] = (double)result[7];
                    linearity[1] = (double)result[8];
                    linearity[2] = (double)result[9];
                    linearity[3] = (double)result[10];
                    linearity[4] = (double)result[11];
                    linearity[5] = (double)result[12];

                    if (log != null)
                    {
                        log.LogInfo($"JointSensitivityCalibration executed successfully: {errcode}");
                        log.LogInfo($"Calibration results: J1={calibResult[0]:F4}, J2={calibResult[1]:F4}, J3={calibResult[2]:F4}, J4={calibResult[3]:F4}, J5={calibResult[4]:F4}, J6={calibResult[5]:F4}");
                        log.LogInfo($"Linearity results: J1={linearity[0]:F4}, J2={linearity[1]:F4}, J3={linearity[2]:F4}, J4={linearity[3]:F4}, J5={linearity[4]:F4}, J6={linearity[5]:F4}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in JointSensitivityCalibration: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
       * @brief 关节扭矩传感器灵敏度数据采集
       * @return 错误码
       */
        public int JointSensitivityCollect()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {

                int rtn = proxy.JointSensitivityCollect();

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute JointSensitivityCollect fail: {rtn}");
                    }
                    else
                    {
                        log.LogInfo($"JointSensitivityCollect executed successfully: {rtn}");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in JointSensitivityCollect: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /// <summary>
        /// 清空运动指令队列
        /// </summary>
        /// <returns>错误码</returns>
        public int MotionQueueClear()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = (int)proxy.MotionQueueClear();

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute MotionQueueClear fail: {rtn}.");
                    }
                    else
                    {
                        log.LogInfo("MotionQueueClear executed successfully.");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in MotionQueueClear: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 获取机器人8个从站端口错误帧数
        /// </summary>
        /// <param name="inRecvErr">输入接收错误帧数 (长度8)</param>
        /// <param name="inCRCErr">输入CRC错误帧数 (长度8)</param>
        /// <param name="inTransmitErr">输入转发错误帧数 (长度8)</param>
        /// <param name="inLinkErr">输入链接错误帧数 (长度8)</param>
        /// <param name="outRecvErr">输出接收错误帧数 (长度8)</param>
        /// <param name="outCRCErr">输出CRC错误帧数 (长度8)</param>
        /// <param name="outTransmitErr">输出转发错误帧数 (长度8)</param>
        /// <param name="outLinkErr">输出链接错误帧数 (长度8)</param>
        /// <returns>错误码</returns>
        public int GetSlavePortErrCounter(
            ref int[] inRecvErr,
            ref int[] inCRCErr,
            ref int[] inTransmitErr,
            ref int[] inLinkErr,
            ref int[] outRecvErr,
            ref int[] outCRCErr,
            ref int[] outTransmitErr,
            ref int[] outLinkErr)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = (object[])proxy.GetSlavePortErrCounter();

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetSlavePortErrCounter fail: {errcode}.");
                    }
                    return errcode;
                }

                string paramStr = (string)result[1];
                string[] parts = paramStr.Split(',');

                if (parts.Length != 64)
                {
                    if (log != null)
                    {
                        log.LogError("GetSlavePortErrCounter: Invalid data count, expected 64, got " + parts.Length);
                    }
                    return -1;
                }

                // 初始化所有输出数组
                inRecvErr = new int[8];
                inCRCErr = new int[8];
                inTransmitErr = new int[8];
                inLinkErr = new int[8];
                outRecvErr = new int[8];
                outCRCErr = new int[8];
                outTransmitErr = new int[8];
                outLinkErr = new int[8];

                for (int i = 0; i < 8; i++)
                {
                    inRecvErr[i] = int.Parse(parts[i * 4]);
                    inCRCErr[i] = int.Parse(parts[i * 4 + 1]);
                    inTransmitErr[i] = int.Parse(parts[i * 4 + 2]);
                    inLinkErr[i] = int.Parse(parts[i * 4 + 3]);

                    outRecvErr[i] = int.Parse(parts[i * 4 + 32]);
                    outCRCErr[i] = int.Parse(parts[i * 4 + 32 + 1]);
                    outTransmitErr[i] = int.Parse(parts[i * 4 + 32 + 2]);
                    outLinkErr[i] = int.Parse(parts[i * 4 + 32 + 3]);
                }

                if (log != null)
                {
                    log.LogInfo("GetSlavePortErrCounter executed successfully.");
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetSlavePortErrCounter: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 从站端口错误帧清零
        * @param [in] slaveID 从站编号0~7
        * @return 错误码
        */
        public int SlavePortErrCounterClear(int slaveID)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] param = new object[1];
                param[0] = slaveID;

                int rtn = (int)proxy.SlavePortErrCounterClear(slaveID);

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute SlavePortErrCounterClear fail: {rtn}.");
                    }
                    else
                    {
                        log.LogInfo($"SlavePortErrCounterClear executed successfully for slaveID={slaveID}.");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SlavePortErrCounterClear: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 设置各轴速度前馈系数
        * @param [in] radio 各轴速度前馈系数
        * @return 错误码
        */
        public int SetVelFeedForwardRatio(double[] radio)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {

                int rtn = (int)proxy.SetVelFeedForwardRatio(radio);

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute SetVelFeedForwardRatio fail: {rtn}.");
                    }
                    else
                    {
                        log.LogInfo($"SetVelFeedForwardRatio executed successfully: [{string.Join(", ", radio)}]");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetVelFeedForwardRatio: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取各轴速度前馈系数
        * @param [out] radio 各轴速度前馈系数
        * @return 错误码
        */
        public int GetVelFeedForwardRatio(ref double[] radio)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
     
                object[] result = (object[])proxy.GetVelFeedForwardRatio();

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute GetVelFeedForwardRatio fail: {errcode}.");
                    }
                    return errcode;
                }

                // 分配并填充数组
                radio = new double[6];
                for (int i = 0; i < 6; i++)
                {
                    radio[i] = (double)result[i + 1];
                }

                if (log != null)
                {
                    log.LogInfo("GetVelFeedForwardRatio executed successfully.");
                    log.LogInfo($"Coefficients: J1={radio[0]:F4}, J2={radio[1]:F4}, J3={radio[2]:F4}, J4={radio[3]:F4}, J5={radio[4]:F4}, J6={radio[5]:F4}");
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in GetVelFeedForwardRatio: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /// <summary>
        /// 机器人MCU日志生成
        /// </summary>
        /// <returns>错误码</returns>
        public int RobotMCULogCollect()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = (int)proxy.RobotMCULogCollect();

                if (log != null)
                {
                    if (rtn != 0)
                    {
                        log.LogError($"Execute RobotMCULogCollect fail: {rtn}.");
                    }
                    else
                    {
                        log.LogInfo("RobotMCULogCollect executed successfully.");
                    }
                }

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in RobotMCULogCollect: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }



        /**
        * @brief 获取关节扭矩传感器迟滞误差
        * @param [out] hysteresisError j1~j6关节迟滞误差
        * @return 错误码
        */
        public int JointHysteresisError(ref double[] hysteresisError)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.JointHysteresisError();

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute JointHysteresisError fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    // 初始化迟滞误差数组
                    hysteresisError = new double[6];
                    hysteresisError[0] = (double)result[1];
                    hysteresisError[1] = (double)result[2];
                    hysteresisError[2] = (double)result[3];
                    hysteresisError[3] = (double)result[4];
                    hysteresisError[4] = (double)result[5];
                    hysteresisError[5] = (double)result[6];

                    if (log != null)
                    {
                        log.LogInfo($"JointHysteresisError executed successfully: {errcode}");
                        log.LogInfo($"Hysteresis error results: J1={hysteresisError[0]:F4}, J2={hysteresisError[1]:F4}, J3={hysteresisError[2]:F4}, J4={hysteresisError[3]:F4}, J5={hysteresisError[4]:F4}, J6={hysteresisError[5]:F4}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in JointHysteresisError: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取关节扭矩传感器重复精度
        * @param [out] repeatability j1~j6关节重复精度
        * @return 错误码
        */
        public int JointRepeatability(ref double[] repeatability)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.JointRepeatability();

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"Execute JointRepeatability fail: {errcode}");
                    }
                    return errcode;
                }
                else
                {
                    // 初始化重复精度数组
                    repeatability = new double[6];
                    repeatability[0] = (double)result[1];
                    repeatability[1] = (double)result[2];
                    repeatability[2] = (double)result[3];
                    repeatability[3] = (double)result[4];
                    repeatability[4] = (double)result[5];
                    repeatability[5] = (double)result[6];

                    if (log != null)
                    {
                        log.LogInfo($"JointRepeatability executed successfully: {errcode}");
                        log.LogInfo($"Repeatability results: J1={repeatability[0]:F4}, J2={repeatability[1]:F4}, J3={repeatability[2]:F4}, J4={repeatability[3]:F4}, J5={repeatability[4]:F4}, J6={repeatability[5]:F4}");
                    }
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in JointRepeatability: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 设置关节力传感器参数
        * @param [in] M J1-J6质量系数[]
        * @param [in] B J1-J6阻尼系数[]
        * @param [in] K J1-J6刚度系数[]
        * @param [in] threshold 力控制阈值，Nm
        * @param [in] sensitivity 灵敏度,Nm/V,[]
        * @param [in] setZeroFlag 功能开启标志位；0-关闭；1-开启；2-位置1记录零点；3-位置2记录零点
        * @return 错误码
        */
        public int SetAdmittanceParams(double[] M, double[] B, double[] K, double[] threshold, double[] sensitivity, int setZeroFlag)
        {
            //log.LogInfo($"SetAdmittanceParams");
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = -1;

                // 构建与C++完全一致的参数数组
                object[] admittanceParams = new object[31];

                // M参数 (0-5)
                admittanceParams[0] = M[0];
                admittanceParams[1] = M[1];
                admittanceParams[2] = M[2];
                admittanceParams[3] = M[3];
                admittanceParams[4] = M[4];
                admittanceParams[5] = M[5];

                // B参数 (6-11)
                admittanceParams[6] = B[0];
                admittanceParams[7] = B[1];
                admittanceParams[8] = B[2];
                admittanceParams[9] = B[3];
                admittanceParams[10] = B[4];
                admittanceParams[11] = B[5];

                // K参数 (12-17)
                admittanceParams[12] = K[0];
                admittanceParams[13] = K[1];
                admittanceParams[14] = K[2];
                admittanceParams[15] = K[3];
                admittanceParams[16] = K[4];
                admittanceParams[17] = K[5];

                // threshold参数 (18-23)
                admittanceParams[18] = threshold[0];
                admittanceParams[19] = threshold[1];
                admittanceParams[20] = threshold[2];
                admittanceParams[21] = threshold[3];
                admittanceParams[22] = threshold[4];
                admittanceParams[23] = threshold[5];

                // sensitivity参数 (24-29)
                admittanceParams[24] = sensitivity[0];
                admittanceParams[25] = sensitivity[1];
                admittanceParams[26] = sensitivity[2];
                admittanceParams[27] = sensitivity[3];
                admittanceParams[28] = sensitivity[4];
                admittanceParams[29] = sensitivity[5];

                // setZeroFlag参数 (30)
                admittanceParams[30] = setZeroFlag;

                // 调用RPC
                rtn = proxy.SetAdmittanceParams(admittanceParams);

                if (log != null)
                {
                    log.LogInfo($"SetAdmittanceParams called with {admittanceParams.Length} parameters. Return: {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in SetAdmittanceParams: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 移动到相贯线起始点
        * @param [in] mainPoint 主管6个示教点的笛卡尔位姿
        * @param [in] piecePoint 辅管6个示教点的笛卡尔位姿
        * @param [in] tool 工具坐标系编号
        * @param [in] wobj 工件坐标系编号
        * @param [in] vel 速度百分比
        * @param [in] acc 加速度百分比
        * @param [in] ovl 速度缩放因子
        * @param [in] oacc 加速度缩放因子
        * @param [in] moveType 运动类型; 0-PTP；1-LIN
        * @return 错误码
        */
        public int MoveToIntersectLineStart(DescPose[] mainPoint, DescPose[] piecePoint, int tool, int wobj, double vel, double acc, double ovl, double oacc, int moveType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }


            ExaxisPos[] mainExaxisPos = new ExaxisPos[6];
            ExaxisPos[] pieceExaxisPos = new ExaxisPos[6];

            for (int i = 0; i < 6; i++)
            {
                mainExaxisPos[i] = new ExaxisPos(0,0,0,0);
                pieceExaxisPos[i] = new ExaxisPos(0, 0, 0, 0);
            }
            int extAxisFlag = 0;
            ExaxisPos exaxisPos = new ExaxisPos(0,0,0,0);
            int moveDirection = 0;
            DescPose offset = new DescPose(0, 0, 0, 0, 0, 0);
            int errcode = MoveToIntersectLineStart(mainPoint, mainExaxisPos, piecePoint, pieceExaxisPos, extAxisFlag, exaxisPos, tool, wobj, vel, acc, ovl, oacc, moveType, moveDirection, offset);

            return errcode;
        }

        /**
         * @brief 移动到相贯线起始点
         * @param [in] mainPoint 主管6个示教点的笛卡尔位姿
         * @param [in] mainExaxisPos 主管6个示教点扩展轴位置
         * @param [in] piecePoint 辅管6个示教点的笛卡尔位姿
         * @param [in] pieceExaxisPos 拼接管6个示教点扩展轴位置
         * @param [in] extAxisFlag 是否启用扩展轴；0-不启用；1-启用
         * @param [in] exaxisPos 起点扩展轴位置
         * @param [in] tool 工具坐标系编号
         * @param [in] wobj 工件坐标系编号
         * @param [in] vel 速度百分比
         * @param [in] acc 加速度百分比
         * @param [in] ovl 速度缩放因子
         * @param [in] oacc 加速度缩放因子
         * @param [in] moveType 运动类型; 0-PTP；1-LIN
         * @param [in] moveDirection 运动方向；0-顺时针；1-逆时针
         * @param [in] offset 偏移量
         * @return 错误码
         */
        public int MoveToIntersectLineStart(DescPose[] mainPoint, ExaxisPos[] mainExaxisPos, DescPose[] piecePoint, ExaxisPos[] pieceExaxisPos, int extAxisFlag, ExaxisPos exaxisPos, int tool, int wobj, double vel, double acc, double ovl, double oacc, int moveType, int moveDirection, DescPose offset)
        {
          
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
           
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {

                Console.WriteLine(1111);
                int errcode = 0;

                // 构建与C++完全一致的参数数组
                object[] intersectParams = new object[139];

                // 主管6个示教点数据 (0-35)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 6 + 0] = mainPoint[i].tran.x;
                    intersectParams[i * 6 + 1] = mainPoint[i].tran.y;
                    intersectParams[i * 6 + 2] = mainPoint[i].tran.z;
                    intersectParams[i * 6 + 3] = mainPoint[i].rpy.rx;
                    intersectParams[i * 6 + 4] = mainPoint[i].rpy.ry;
                    intersectParams[i * 6 + 5] = mainPoint[i].rpy.rz;
                }
                Console.WriteLine(22222);
                // 主管扩展轴位置 (36-59)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 4 + 0 + 36] = mainExaxisPos[i].ePos[0];
                    intersectParams[i * 4 + 1 + 36] = mainExaxisPos[i].ePos[1];
                    intersectParams[i * 4 + 2 + 36] = mainExaxisPos[i].ePos[2];
                    intersectParams[i * 4 + 3 + 36] = mainExaxisPos[i].ePos[3];
                }
                Console.WriteLine(33333);
                // 辅管6个示教点数据 (60-95)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 6 + 0 + 60] = piecePoint[i].tran.x;
                    intersectParams[i * 6 + 1 + 60] = piecePoint[i].tran.y;
                    intersectParams[i * 6 + 2 + 60] = piecePoint[i].tran.z;
                    intersectParams[i * 6 + 3 + 60] = piecePoint[i].rpy.rx;
                    intersectParams[i * 6 + 4 + 60] = piecePoint[i].rpy.ry;
                    intersectParams[i * 6 + 5 + 60] = piecePoint[i].rpy.rz;
                }
                Console.WriteLine(4444);
                // 辅管扩展轴位置 (96-119)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 4 + 0 + 96] = pieceExaxisPos[i].ePos[0];
                    intersectParams[i * 4 + 1 + 96] = pieceExaxisPos[i].ePos[1];
                    intersectParams[i * 4 + 2 + 96] = pieceExaxisPos[i].ePos[2];
                    intersectParams[i * 4 + 3 + 96] = pieceExaxisPos[i].ePos[3];
                }

                // 扩展轴标志和位置 (120-124)
                intersectParams[120] = extAxisFlag;
                intersectParams[121] = exaxisPos.ePos[0];
                intersectParams[122] = exaxisPos.ePos[1];
                intersectParams[123] = exaxisPos.ePos[2];
                intersectParams[124] = exaxisPos.ePos[3];

                // 工具和工作坐标系参数 (125-126)
                intersectParams[125] = tool;
                intersectParams[126] = wobj;

                // 运动参数 (127-132)
                intersectParams[127] = vel;
                intersectParams[128] = acc;
                intersectParams[129] = ovl;
                intersectParams[130] = oacc;
                intersectParams[131] = moveType;
                intersectParams[132] = moveDirection;

                // 偏移量参数 (133-138)
                intersectParams[133] = offset.tran.x;
                intersectParams[134] = offset.tran.y;
                intersectParams[135] = offset.tran.z;
                intersectParams[136] = offset.rpy.rx;
                intersectParams[137] = offset.rpy.ry;
                intersectParams[138] = offset.rpy.rz;

                // 调用RPC
          
                errcode = proxy.MoveToIntersectLineStart(intersectParams);
                Console.WriteLine(33333);
                if (log != null)
                {
                    log.LogInfo($"MoveToIntersectLineStart called with {intersectParams.Length} parameters. Return: {errcode}");
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    Console.WriteLine($"Exception in MoveToIntersectLineStart: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 相贯线运动
         * @param [in] mainPoint 主管6个示教点的笛卡尔位姿
         * @param [in] piecePoint 辅管6个示教点的笛卡尔位姿
         * @param [in] tool 工具坐标系编号
         * @param [in] wobj 工件坐标系编号
         * @param [in] vel 速度百分比
         * @param [in] acc 加速度百分比
         * @param [in] ovl 速度缩放因子
         * @param [in] oacc 加速度缩放因子
         * @param [in] moveDirection 运动方向; 0-顺时针；1-逆时针
         * @return 错误码
         */
        public int MoveIntersectLine(DescPose[] mainPoint, DescPose[] piecePoint, int tool, int wobj, double vel, double acc, double ovl, double oacc, int moveDirection)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            ExaxisPos[] mainExaxisPos = new ExaxisPos[6];
            ExaxisPos[] pieceExaxisPos = new ExaxisPos[6];

            for (int i = 0; i < 6; i++)
            {
                mainExaxisPos[i] = new ExaxisPos(0, 0, 0, 0);
                pieceExaxisPos[i] = new ExaxisPos(0, 0, 0, 0);
            }
            int extAxisFlag = 0;
            ExaxisPos[] exaxisPos = new ExaxisPos[4];
            for (int i = 0; i < 4; i++)
            {
                exaxisPos[i] = new ExaxisPos(0, 0, 0, 0);
              
            }
            DescPose offset = new DescPose(0,0,0,0,0,0);
            int errcode = MoveIntersectLine(mainPoint, mainExaxisPos, piecePoint, pieceExaxisPos, extAxisFlag, exaxisPos, tool, wobj, vel, acc, ovl, oacc, moveDirection, offset);

            return errcode;
        }

        /**
         * @brief 相贯线运动
         * @param [in] mainPoint 主管6个示教点的笛卡尔位姿
         * @param [in] mainExaxisPos 主管6个示教点扩展轴位置
         * @param [in] piecePoint 辅管6个示教点的笛卡尔位姿
         * @param [in] pieceExaxisPos 拼接管6个示教点扩展轴位置
         * @param [in] extAxisFlag 是否启用扩展轴；0-不启用；1-启用
         * @param [in] exaxisPos 起点扩展轴位置
         * @param [in] tool 工具坐标系编号
         * @param [in] wobj 工件坐标系编号
         * @param [in] vel 速度百分比
         * @param [in] acc 加速度百分比
         * @param [in] ovl 速度缩放因子
         * @param [in] oacc 加速度缩放因子
         * @param [in] moveDirection 运动方向; 0-顺时针；1-逆时针
         * @param [in] offset 偏移量
         * @return 错误码
         */
        public int MoveIntersectLine(DescPose[] mainPoint, ExaxisPos[] mainExaxisPos, DescPose[] piecePoint, ExaxisPos[] pieceExaxisPos, int extAxisFlag, ExaxisPos[] exaxisPos, int tool, int wobj, double vel, double acc, double ovl, double oacc, int moveDirection, DescPose offset)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 构建与C++完全一致的参数数组
                object[] intersectParams = new object[150];

                // 主管6个示教点数据 (0-35)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 6 + 0] = mainPoint[i].tran.x;
                    intersectParams[i * 6 + 1] = mainPoint[i].tran.y;
                    intersectParams[i * 6 + 2] = mainPoint[i].tran.z;
                    intersectParams[i * 6 + 3] = mainPoint[i].rpy.rx;
                    intersectParams[i * 6 + 4] = mainPoint[i].rpy.ry;
                    intersectParams[i * 6 + 5] = mainPoint[i].rpy.rz;
                }

                // 主管扩展轴位置 (36-59)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 4 + 0 + 36] = mainExaxisPos[i].ePos[0];
                    intersectParams[i * 4 + 1 + 36] = mainExaxisPos[i].ePos[1];
                    intersectParams[i * 4 + 2 + 36] = mainExaxisPos[i].ePos[2];
                    intersectParams[i * 4 + 3 + 36] = mainExaxisPos[i].ePos[3];
                }

                // 辅管6个示教点数据 (60-95)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 6 + 0 + 60] = piecePoint[i].tran.x;
                    intersectParams[i * 6 + 1 + 60] = piecePoint[i].tran.y;
                    intersectParams[i * 6 + 2 + 60] = piecePoint[i].tran.z;
                    intersectParams[i * 6 + 3 + 60] = piecePoint[i].rpy.rx;
                    intersectParams[i * 6 + 4 + 60] = piecePoint[i].rpy.ry;
                    intersectParams[i * 6 + 5 + 60] = piecePoint[i].rpy.rz;
                }

                // 辅管扩展轴位置 (96-119)
                for (int i = 0; i < 6; i++)
                {
                    intersectParams[i * 4 + 0 + 96] = pieceExaxisPos[i].ePos[0];
                    intersectParams[i * 4 + 1 + 96] = pieceExaxisPos[i].ePos[1];
                    intersectParams[i * 4 + 2 + 96] = pieceExaxisPos[i].ePos[2];
                    intersectParams[i * 4 + 3 + 96] = pieceExaxisPos[i].ePos[3];
                }

                // 扩展轴标志 (120)
                intersectParams[120] = extAxisFlag;

                // 扩展轴位置 (121-136)
                for (int i = 0; i < 4; i++)
                {
                    intersectParams[121 + i * 4] = exaxisPos[i].ePos[0];
                    intersectParams[122 + i * 4] = exaxisPos[i].ePos[1];
                    intersectParams[123 + i * 4] = exaxisPos[i].ePos[2];
                    intersectParams[124 + i * 4] = exaxisPos[i].ePos[3];
                }

                // 工具和工作坐标系参数 (137-138)
                intersectParams[137] = tool;
                intersectParams[138] = wobj;

                // 运动参数 (139-143)
                intersectParams[139] = vel;
                intersectParams[140] = acc;
                intersectParams[141] = ovl;
                intersectParams[142] = oacc;
                intersectParams[143] = moveDirection;

                // 偏移量参数 (144-149)
                intersectParams[144] = offset.tran.x;
                intersectParams[145] = offset.tran.y;
                intersectParams[146] = offset.tran.z;
                intersectParams[147] = offset.rpy.rx;
                intersectParams[148] = offset.rpy.ry;
                intersectParams[149] = offset.rpy.rz;

                // 调用RPC
                errcode = proxy.MoveIntersectLine(intersectParams);

                if (log != null)
                {
                    log.LogInfo($"MoveIntersectLine called with {intersectParams.Length} parameters. Return: {errcode}");
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in MoveIntersectLine: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 开启力矩补偿功能及补偿系数
        * @param [in] status 开关，0-关闭；1-开启
        * @param [in] torqueCoeff J1-J6力矩补偿系数[0-1]
        * @return 错误码
        */
        public int SetCoderCompenParams(int status, double[] torqueCoeff)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;
                object[] param = new object[7];

                param[0] = status;
                param[1] = torqueCoeff[0];
                param[2] = torqueCoeff[1];
                param[3] = torqueCoeff[2];
                param[4] = torqueCoeff[3];
                param[5] = torqueCoeff[4];
                param[6] = torqueCoeff[5];

                errcode = proxy.SetCoderCompenParams(param);

                return errcode;
            }
            catch
            {
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 光电传感器TCP标定-计算工具RPY
        * @param [in] Btool 机器人笛卡尔位置
        * @param [in] Etool 当前工具坐标系数值
        * @param [in] senser 当前传感器坐标系数值(暂未开放)
        * @param [in] radius 圆周运动半径mm(暂未开放)
        * @param [in] dz 沿基座标系z轴负方向运动距离；当dz = 10000时，函数直接返回工具RPY
        * @param [out] TCPRPY 工具RPY数值
        * @return 错误码
        */
        public int TCPComputeRPY(DescPose Btool, DescPose Etool, DescPose sensor, double radius, double dz, out Rpy TCPRPY)
        {
            TCPRPY = new Rpy();

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 构建与C++完全一致的参数数组 (24个参数)
                object[] param = new object[24];

                param[0] = Btool.tran.x;
                param[1] = Btool.tran.y;
                param[2] = Btool.tran.z;
                param[3] = Btool.rpy.rx;
                param[4] = Btool.rpy.ry;
                param[5] = Btool.rpy.rz;
                param[6] = Etool.tran.x;
                param[7] = Etool.tran.y;
                param[8] = Etool.tran.z;
                param[9] = Etool.rpy.rx;
                param[10] = Etool.rpy.ry;
                param[11] = Etool.rpy.rz;
                param[12] = sensor.tran.x;
                param[13] = sensor.tran.y;
                param[14] = sensor.tran.z;
                param[15] = sensor.rpy.rx;
                param[16] = sensor.rpy.ry;
                param[17] = sensor.rpy.rz;
                param[18] = radius;
                param[19] = dz;
                param[20] = 0.0;
                param[21] = 0.0;
                param[22] = 0.0;
                param[23] = 0.0;

                // 调用RPC方法
                object[] result = proxy.TCPComputeRPY(param);

                errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    TCPRPY.rx = Convert.ToDouble(result[1]);
                    TCPRPY.ry = Convert.ToDouble(result[2]);
                    TCPRPY.rz = Convert.ToDouble(result[3]);
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"execute TCPComputeRPY fail {errcode}");
                    }
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in TCPComputeRPY: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 光电传感器TCP标定-计算工具XYZ
        * @param [in] select 0-计算工具TCP；1-计算传感器原点；2-计算传感器姿态；3-直接返回工具TCP；4-记录当前工件坐标系和工具坐标系
        * @param [in] originDirection 0-X方向；1-Y方向；2-Z方向
        * @param [in] pos1 机器人笛卡尔位置1
        * @param [in] pos2 机器人笛卡尔位置2
        * @param [in] pos3 机器人笛卡尔位置3
        * @param [in] pos4 机器人笛卡尔位置4
        * @param [out] TCP 工具XYZ数值
        * @return 错误码
        */
        public int TCPComputeXYZ(int select, double originDirection, DescTran pos1, DescTran pos2,DescTran pos3, DescTran pos4, out DescTran TCP)
        {
            TCP = new DescTran();

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 构建与C++完全一致的参数数组 (14个参数)
                object[] param = new object[14];

                param[0] = select;
                param[1] = originDirection;
                param[2] = pos1.x;
                param[3] = pos1.y;
                param[4] = pos1.z;
                param[5] = pos2.x;
                param[6] = pos2.y;
                param[7] = pos2.z;
                param[8] = pos3.x;
                param[9] = pos3.y;
                param[10] = pos3.z;
                param[11] = pos4.x;
                param[12] = pos4.y;
                param[13] = pos4.z;

                // 调用RPC方法
                object[] result = proxy.TCPComputeXYZ(param);

                errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    TCP.x = Convert.ToDouble(result[1]);
                    TCP.y = Convert.ToDouble(result[2]);
                    TCP.z = Convert.ToDouble(result[3]);
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"execute TCPComputeXYZ fail {errcode}");
                    }
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in TCPComputeXYZ: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 光电传感器TCP标定-开始记录末端法兰中心位置
        * @return 错误码
        */
        public int TCPRecordFlangePosStart()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 调用无参数的RPC方法
                object[] param = new object[0];
                errcode = proxy.TCPRecordFlangePosStart(param);

                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"execute TCPRecordFlangePosStart fail: {errcode}");
                    }
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in TCPRecordFlangePosStart: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 光电传感器TCP标定-停止记录末端法兰中心位置
        * @return 错误码
        */
        public int TCPRecordFlangePosEnd()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 调用无参数的RPC方法
                object[] param = new object[0];
                errcode = proxy.TCPRecordFlangePosEnd(param);

                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"execute TCPRecordFlangePosEnd fail: {errcode}");
                    }
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in TCPRecordFlangePosEnd: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 光电传感器TCP标定-获取末端工具中心点位置
        * @param [out] TCP 工具中心点位置(x,y,z)
        * @return 错误码
        */
        public int TCPGetRecordFlangePos(out DescTran TCP)
        {
            TCP = new DescTran();

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 调用无参数的RPC方法
                object[] param = new object[0];
                object[] result = proxy.TCPGetRecordFlangePos(param);

                errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    TCP.x = Convert.ToDouble(result[1]);
                    TCP.y = Convert.ToDouble(result[2]);
                    TCP.z = Convert.ToDouble(result[3]);
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"execute TCPGetRecordFlangePos fail {errcode}");
                    }
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in TCPGetRecordFlangePos: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 光电传感器TCP标定
        * @param [in] luaPath 自动标定lua程序路径："FR_CalibrateTheToolTcp.lua"
        * @param [in] offsetX 示教点偏移(x,y,z)mm
        * @param [out] TCP 标定后的工具坐标系(x,y,z,rx,ry,rz)
        * @return 错误码
        */
        public int PhotoelectricSensorTCPCalibration(string luaPath, DescTran offset, out DescPose TCP)
        {
            TCP = new DescPose();

            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = 0;

                // 设置系统变量
                rtn = SetSysVarValue(1, offset.x);
                if (rtn != 0)
                {
                    return rtn;
                }

                rtn = SetSysVarValue(2, offset.y);
                if (rtn != 0)
                {
                    return rtn;
                }

                rtn = SetSysVarValue(3, offset.z);
                if (rtn != 0)
                {
                    return rtn;
                }

                // 设置模式
                rtn = Mode(0);
                if (rtn != 0)
                {
                    return rtn;
                }

                // 加载并运行Lua程序
                rtn = ProgramLoad(luaPath);
                if (rtn != 0)
                {
                    return rtn;
                }

                rtn = ProgramRun();
                if (rtn != 0)
                {
                    return rtn;
                }

                // 等待2秒
                Thread.Sleep(2 * 1000);

                // 等待程序运行完成
                while (robot_state_pkg.program_state != 1)
                {
                    Thread.Sleep(200);
                }

                // 获取工具TCP
                DescTran pos1 = new DescTran();
                DescTran pos2 = new DescTran();
                DescTran pos3 = new DescTran();
                DescTran pos4 = new DescTran();

                rtn = TCPComputeXYZ(3, 0, pos1, pos2, pos3, pos4, out TCP.tran);
                if (rtn != 0)
                {
                    return rtn;
                }

                // 获取工具RPY
                DescPose Btool = new DescPose();
                DescPose Etool = new DescPose();
                DescPose sensor = new DescPose();
                double radius = 1.0;

                Rpy tcpRpy = new Rpy();
                rtn = TCPComputeRPY(Btool, Etool, sensor, radius, 10000, out tcpRpy);
                TCP.rpy = tcpRpy;

                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in PhotoelectricSensorTCPCalibration: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 激光焊缝轨迹记录及复现
        * @param [in] delayMode 模式 0-延时时间 1-延时距离
        * @param [in] delayTime 延时时间 单位ms
        * @param [in] delayDisExAxisNum 扩展轴编号
        * @param [in] delayDis 延时距离 单位mm
        * @param [in] sensitivePara 补偿灵敏系数
        * @param [in] trackMode 定点跟踪类型。0-扩展轴异步运动；1-机器人
        * @param [in] triggerMode 定点跟踪触发方式。0-跟踪时长；1-IO
        * @param [in] runTime 机器人定点跟踪时长(s)
        * @param [in] speed 速度 单位%
        * @return 错误码
        */
        public int LaserSensorRecordandReplay(int delayMode, int delayTime, int delayDisExAxisNum,double delayDis, double sensitivePara, int trackMode, int triggerMode,double runTime, double speed)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 直接传递参数，不要包装成数组
                errcode = proxy.LaserSensorRecordandReplay(
                    4,        // param0: 固定值
                    delayTime, // param1
                    speed,     // param2
                    delayMode, // param3
                    delayDisExAxisNum, // param4
                    delayDis,  // param5
                    sensitivePara, // param6
                    trackMode, // param7
                    triggerMode, // param8
                    runTime    // param9
                );


                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"execute LaserSensorRecordandReplay fail {errcode}");
                    }
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in LaserSensorRecordandReplay: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 原地空运动
        * @return 错误码
        */
        public int MoveStationary()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;

                // 准备参数数组（无参数方法）


                // 调用RPC方法
                errcode = proxy.MoveStationary();

                if (errcode != 0)
                {
                    if (log != null)
                    {
                        log.LogError($"execute MoveStationary fail {errcode}");
                    }
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14; // 机器人状态错误码
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"Exception in MoveStationary: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待原地空运动完成
         * @return 错误码
         */
        public int WaitStationaryMotionDone()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int errcode = proxy.WaitStationaryMotionDone();
                if (errcode != 0)
                {
                    log?.LogError($"execute WaitStationaryMotionDone fail {errcode}");
                    return errcode;
                }
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 旋转插入
        * @param [in] rcs 参考坐标系，0-工具坐标系，1-基坐标系
        * @param [in] angVelRot 旋转角速度，单位deg/s
        * @param [in] ft  力/扭矩阈值，fx,fy,fz,tx,ty,tz，范围[0~100]
        * @param [in] max_angle 最大旋转角度，单位deg
        * @param [in] orn 力/扭矩方向，1-沿z轴方向，2-绕z轴方向
        * @param [in] max_angAcc 最大旋转加速度，单位deg/s^2，暂不使用，默认为0
        * @param [in] rotorn  旋转方向，1-顺时针，2-逆时针
        * @param [in] strategy 未检测到力/力矩的处理策略，0-报错；1-警告，继续运动
        * @return  错误码
        */
        public int FT_RotInsertion(int rcs, double angVelRot, double ft, double max_angle, int orn, double max_angAcc, int rotorn, int strategy)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = proxy.FT_RotInsertion(rcs, angVelRot, ft, max_angle, orn, max_angAcc, rotorn, strategy);

                if (log != null)
                {
                    log.LogInfo($"FT_RotInsertion: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  螺旋线探索
         * @param  [in] rcs 参考坐标系，0-工具坐标系，1-基坐标系
         * @param  [in] dr 每圈半径进给量
         * @param  [in] ft 力/扭矩阈值，fx,fy,fz,tx,ty,tz，范围[0~100]
         * @param  [in] max_t_ms 最大探索时间，单位ms
         * @param  [in] max_vel 最大线速度，单位mm/s
         * @param  [in] strategy 未检测到力/力矩的处理策略，0-报错；1-警告，继续运动
         * @return  错误码
         */
        public int FT_SpiralSearch(int rcs, float dr, float ft, float max_t_ms, float max_vel, int strategy = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = proxy.FT_SpiralSearch(rcs, dr, ft, max_t_ms, max_vel, strategy);

                if (log != null)
                {
                    log.LogInfo($"FT_SpiralSearch: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief  直线插入
        * @param  [in] rcs 参考坐标系，0-工具坐标系，1-基坐标系
        * @param  [in] ft  力/扭矩阈值，fx,fy,fz,tx,ty,tz，范围[0~100]
        * @param  [in] lin_v 直线速度，单位mm/s
        * @param  [in] lin_a 直线加速度，单位mm/s^2，暂不使用
        * @param  [in] max_dis 最大插入距离，单位mm
        * @param  [in] linorn  插入方向，0-负方向，1-正方向
        * @param  [in] strategy 未检测到力/力矩的处理策略，0-报错；1-警告，继续运动
        * @return  错误码
        */
        public int FT_LinInsertion(int rcs, float ft, float lin_v, float lin_a, float max_dis, byte linorn, int stragety = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = proxy.FT_LinInsertion(rcs, ft, lin_v, lin_a, max_dis, linorn, stragety);

                if (log != null)
                {
                    log.LogInfo($"FT_LinInsertion: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief  表面定位
        * @param  [in] rcs 参考坐标系，0-工具坐标系，1-基坐标系
        * @param  [in] dir  移动方向，1-正方向，2-负方向
        * @param  [in] axis 移动轴，1-x轴，2-y轴，3-z轴
        * @param  [in] lin_v 探索直线速度，单位mm/s
        * @param  [in] lin_a 探索直线加速度，单位mm/s^2，暂不使用，默认为0
        * @param  [in] max_dis 最大探索距离，单位mm
        * @param  [in] ft  动作终止力/扭矩阈值，fx,fy,fz,tx,ty,tz
        * @param  [in] strategy 未检测到力/力矩的处理策略，0-报错；1-警告，继续运动
        * @return  错误码
        */
        public int FT_FindSurface(int rcs, byte dir, byte axis, float lin_v, float lin_a, float max_dis, float ft, int stragety = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = proxy.FT_FindSurface(rcs, dir, axis, lin_v, lin_a, max_dis, ft, stragety);

                if (log != null)
                {
                    log.LogInfo($"FT_FindSurface: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief  计算中间平面位置开始
        * @return  错误码
        */
        public int FT_CalCenterStart()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = proxy.FT_CalCenterStart();

                if (log != null)
                {
                    log.LogInfo($"FT_CalCenterStart: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief  计算中间平面位置结束
        * @param  [out] pos 中间平面位姿
        * @return  错误码
        */
        public int FT_CalCenterEnd(ref DescPose pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                object[] result = proxy.FT_CalCenterEnd();
                int errcode = (int)result[0];
                if (errcode == 0 && result.Length >= 7)
                {
                    pos.tran.x = Convert.ToDouble(result[1]);
                    pos.tran.y = Convert.ToDouble(result[2]);
                    pos.tran.z = Convert.ToDouble(result[3]);
                    pos.rpy.rx = Convert.ToDouble(result[4]);
                    pos.rpy.ry = Convert.ToDouble(result[5]);
                    pos.rpy.rz = Convert.ToDouble(result[6]);
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"FT_CalCenterEnd fail {errcode}");
                    }
                }

                if (log != null)
                {
                    log.LogInfo($"FT_CalCenterEnd: {errcode}");
                }
                return errcode;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief  逆运动学求解，笛卡尔空间包含扩展轴位置
        * @param  [in] type 0-绝对位姿(基坐标系)，1-增量位姿(基坐标系)，2-增量位姿(工具坐标系)
        * @param  [in] desc_pos 笛卡尔位姿
        * @param  [in] exaxis 扩展轴位置
        * @param  [in] tool 工具号
        * @param  [in] workPiece 工件号
        * @param [in] config -1：自动求解，0-7对应八组解
        * @param  [out] joint_pos 关节位置
        * @return  错误码
        */
        public int GetInverseKinExaxis(int type, DescPose desc_pos, ExaxisPos exaxis, int tool, int workPiece, ref JointPos joint_pos, int config = -1)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {

                double[] descPos = new double[6] {
            desc_pos.tran.x,
            desc_pos.tran.y,
            desc_pos.tran.z,
            desc_pos.rpy.rx,
            desc_pos.rpy.ry,
            desc_pos.rpy.rz
             };

                double[] exaxisPos = new double[4] {
            exaxis.ePos[0],
            exaxis.ePos[1],
            exaxis.ePos[2],
            exaxis.ePos[3]
             };
                object[] result = proxy.GetInverseKinExaxis(type, descPos, exaxisPos, tool, workPiece, config);

                int errcode = (int)result[0];

                if (errcode == 0)
                {

                    joint_pos.jPos[0] = (double)result[1];
                    joint_pos.jPos[1] = (double)result[2];
                    joint_pos.jPos[2] = (double)result[3];
                    joint_pos.jPos[3] = (double)result[4];
                    joint_pos.jPos[4] = (double)result[5];
                    joint_pos.jPos[5] = (double)result[6];
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"execute GetInverseKinExaxis fail {errcode}");
                    }
                }

                if (log != null)
                {
                    log.LogInfo($"GetInverseKinExaxis({type}," +
                               $"{descPos[0]},{descPos[1]},{descPos[2]},{descPos[3]},{descPos[4]},{descPos[5]}," +
                               $"{exaxisPos[0]},{exaxisPos[1]},{exaxisPos[2]},{exaxisPos[3]}," +
                               $"{tool},{workPiece},{config}," +
                               $"ref {joint_pos.jPos[0]},ref {joint_pos.jPos[1]},ref {joint_pos.jPos[2]}," +
                               $"ref {joint_pos.jPos[3]},ref {joint_pos.jPos[4]},ref {joint_pos.jPos[5]}) : {errcode}");
                }

                return errcode;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
         * @brief 运动到TPD轨迹记录起点
         * @param [in] name 轨迹文件名
         * @param [in] moveType 运动类型；0-PTP; 1-LIN
         * @param [in] ovl 速度缩放百分比，范围[0~100]
         * @return 错误码
        */
        public int MoveToTPDStart(string name, int moveType, double ovl)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = proxy.MoveToTPDStart(name, moveType, ovl);

                if (log != null)
                {
                    log.LogInfo($"MoveToTPDStart: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 开启末端通用透传功能
        * @param [in] 使能，0-关闭，1-开启
        * @return  错误码
        */
        public int SetAxleGenComEnable(int mode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int rtn = proxy.SetAxleGenComEnable(mode);

                if (log != null)
                {
                    log.LogInfo($"SetAxleGenComEnable: {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 按长度获取周期数据
        * @param [in] len，返回的长度
        * @return  错误码
        */
        public int GetAxleGenComCycleData(int len, ref int[] cycledata)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;
                //int[] cycledata = { };
                // 调用RPC方法
                object[] result = proxy.GetAxleGenComCycleData(len);

                errcode = Convert.ToInt32(result[0]);
                if (errcode == 0)
                {
                    for (int i = 0; i < len; i++)
                    {
                        cycledata[i] = Convert.ToInt32(result[i+1]);
                    }
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"execute GetAxleGenComCycleData fail {errcode}");
                    }
                }
                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 末端发送非周期数据并等待应答
        * @param [in] len_snd，发送的长度
        * @param [in] sndBuff[]，发送数据
        * @param [in] len_rcv，选择接受的长度
        * @param [out] rcvBuff[]，应答的数据
        * @return  错误码
        */
        public int SndRcvAxleGenComCmdData(int len_snd, int[] sndBuff, int len_rcv, ref int[] rcvdata)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int errcode = 0;
                //int[] rcvdata = { };


                // 调用RPC方法
                object[] result = proxy.SndRcvAxleGenComCmdData(len_snd, sndBuff, len_rcv);

                errcode = Convert.ToInt32(result[0]);
                
                if (errcode == 0)
                {
                    for (int i = 0; i < len_rcv; i++)
                    {
                        rcvdata[i] = Convert.ToInt32(result[i + 1]);
                    }
                }
                else
                {
                    Console.WriteLine($" errcode : {errcode}");
                    if (log != null)
                    {
                        log.LogError($"execute SndRcvAxleGenComCmdData fail {errcode}");
                    }
                    return errcode;
                }
                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
        * @brief 设置端口通讯断开时停止机器人运行
        * @param [in] pordID 端口编号 0-8080；1-8083；2-20002；3-20004
        * @param [in] enable 0-关闭；1-开启
        * @param [in] confirmTime 通讯中断确认时长(ms)[0-5000]
        * @return  错误码
        */
        public int SetRobotStopOnComDisc(int portID, bool enable, int confirmTime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int[] input = new int[3];
                input[0] = portID;
                input[1] = enable ? 1 : 0;
                input[2] = confirmTime;

                int errcode = proxy.SetRobotStopOnComDisc(input);

                if (errcode != 0)
                {
                    Console.WriteLine($" errcode : {errcode}");
                    if (log != null)
                    {
                        log.LogError($"execute SetRobotStopOnComDisc fail {errcode}");
                    }
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;

            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取端口通讯断开时停止机器人运行参数
        * @param [in] pordID 端口编号 0-8080；1-8083；2-20002；3-20004
        * @param [out] enable 0-关闭；1-开启
        * @param [out] confirmTime 通讯中断确认时长(ms)[0-5000]
        * @return  错误码
        */
        public int GetRobotStopOnComDisc(int portID, ref bool enable, ref int confirmTime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                int[] input = new int[1];
                input[0] = portID;
                object[] result = proxy.GetRobotStopOnComDisc(input);
                int errcode = Convert.ToInt32(result[0]);

                if (errcode == 0)
                {
                    enable = Convert.ToInt32(result[1]) == 1;
                    confirmTime = Convert.ToInt32(result[2]);
                }
                else
                {
                    Console.WriteLine($" errcode : {errcode}");
                    if (log != null)
                    {
                        log.LogError($"execute GetRobotStopOnComDisc fail {errcode}");
                    }
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                {
                    errcode = 14;
                }

                return errcode;

            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }



        // 新增

        /**
         * @brief 设置可配置CI端口功能
         * @param [in] config CI0-CI7功能编码；
         * 0-无;1-起弧成功;2-焊机准备;3-传送带检测;4-暂停;5-恢复;6-启动;7-停止;
         8-暂停/恢复;9-启动/停止;10-脚踏拖动;11-移至作业原点;12-手自动切换;
         13-焊丝寻位成功;14-运动中断;15-启动主程序;16-启动倒带;17-启动确认;
         18-光电检测信号X;19-光电检测信号Y;20-外部急停输入信号1;21-外部急停输入信号2;
         22-一级缩减模式;23-二级缩减模式;24-三级缩减模式(停止);25-恢复焊接;26-终止焊接;
         27-辅助拖动开启;28-辅助拖动关闭;29-辅助拖动开启/关闭;30-清除所有错误;
         31-手自动切换(高低电平);32-使能;33-去使能;34-使能/去使能(上升下降沿);35-定点跟踪开始/结束;
         36-进入安全速度移动;37-电流环拖动锁定;38-力传感器辅助锁定
         * @return 错误码
         */
        public int SetDIConfig(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetDIConfig(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetDIConfig fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取控制箱可配置CI端口功能
         * @param [out] config CI0-CI7功能编码；
         * 0-无;1-起弧成功;2-焊机准备;3-传送带检测;4-暂停;5-恢复;6-启动;7-停止;
         8-暂停/恢复;9-启动/停止;10-脚踏拖动;11-移至作业原点;12-手自动切换;
         13-焊丝寻位成功;14-运动中断;15-启动主程序;16-启动倒带;17-启动确认;
         18-光电检测信号X;19-光电检测信号Y;20-外部急停输入信号1;21-外部急停输入信号2;
         22-一级缩减模式;23-二级缩减模式;24-三级缩减模式(停止);25-恢复焊接;26-终止焊接;
         27-辅助拖动开启;28-辅助拖动关闭;29-辅助拖动开启/关闭;30-清除所有错误;
         31-手自动切换(高低电平);32-使能;33-去使能;34-使能/去使能(上升下降沿);35-定点跟踪开始/结束;
         36-进入安全速度移动;37-电流环拖动锁定;38-力传感器辅助锁定
         201-外部急停输入信号1-双通道; 202-外部急停输入信号2-双通道; 203-一级缩减模式-双通道;
         204-二级缩减模式-双通道; 205-三级缩减模式-双通道; 206-常规停止-双通道; 207-安全墙1-双通道; 208-安全墙2-双通道;
         209-安全墙3-双通道; 210-安全墙4-双通道; 211-安全墙5-双通道; 212-安全墙6-双通道; 213-安全墙7-双通道;
         214-安全墙8-双通道; 215-安全停止重置-双通道;
         * @return 错误码
         */
        public int GetDIConfig(out int[] config)
        {
            config = new int[8];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0]; // 空数组
                object[] result = proxy.GetDIConfig(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetDIConfig fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 8; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置可配置CO端口功能
         * @param [in] config CO0-CO7功能编码；
         * 0-无;1-机器人报错;2-机器人运动中;3-喷涂启停;4-喷涂清枪;5-送气信号;6-起弧信号;7-点动送丝;
            8-反向送丝;9-JOB输入口1;10-JOB输入口2;11-JOB输入口3;12-传送带启停控制;13-机器人暂停中;14-到达作业原点;
            15-到达干涉区;16-焊丝寻位启停控制;17-机器人启动完成;18-程序启动停止;19-自动手动模式;20-急停输出信号1-安全;
            21-急停输出信号2-安全;22-LUA脚本程序运行停止;23-安全状态输出-安全;24-保护性停止状态输出-安全;
            25-机器人运动中-安全;26-机器人缩减模式-安全;27-机器人非缩减模式-安全;28-机器人非停止;29-机器人报错-指令点错误;
            30-机器人报错-驱动器错误;31-机器人报错-超出软限位错误;32-机器人报错-碰撞错误;33-机器人报错-活动从站数量错误;
            34-机器人报错-从站错误;35-机器人报错-IO错误;36-机器人报错-夹爪错误;37-机器人报错-文件错误;38-机器人报错-奇异位姿错误;
            39-机器人报错-驱动器通信错误;40-机器人报错-参数错误;41-机器人报错-外部轴超出软限位错误;42-机器人警告-警告;
            43-机器人警告-安全门警告;44-机器人警告-运动警告;45-机器人警告-干涉区警告;46-机器人警告-安全墙警告;
            47-使能状态;48-断线自动抬升中;49-立方体1干涉警告;50-立方体2干涉警告;51-立方体3干涉警告;52-立方体4干涉警告;
            201-急停输出信号1-双通道; 202-急停输出信号2-双通道; 203-安全状态输出-双通道; 204-保护性停止状态输出-双通道; 205-机器人运动中-双通道;
            206-机器人缩减模式-双通道; 207-机器人非缩减模式-双通道;
         * @return 错误码
         */
        public int SetDOConfig(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetDOConfig(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetDOConfig fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取可配置CO端口功能
        * @param [out] config CO0-CO7功能编码；
        * 0-无;1-机器人报错;2-机器人运动中;3-喷涂启停;4-喷涂清枪;5-送气信号;6-起弧信号;7-点动送丝;
        8-反向送丝;9-JOB输入口1;10-JOB输入口2;11-JOB输入口3;12-传送带启停控制;13-机器人暂停中;14-到达作业原点;
        15-到达干涉区;16-焊丝寻位启停控制;17-机器人启动完成;18-程序启动停止;19-自动手动模式;20-急停输出信号1-安全;
        21-急停输出信号2-安全;22-LUA脚本程序运行停止;23-安全状态输出-安全;24-保护性停止状态输出-安全;
        25-机器人运动中-安全;26-机器人缩减模式-安全;27-机器人非缩减模式-安全;28-机器人非停止;29-机器人报错-指令点错误;
        30-机器人报错-驱动器错误;31-机器人报错-超出软限位错误;32-机器人报错-碰撞错误;33-机器人报错-活动从站数量错误;
        34-机器人报错-从站错误;35-机器人报错-IO错误;36-机器人报错-夹爪错误;37-机器人报错-文件错误;38-机器人报错-奇异位姿错误;
        39-机器人报错-驱动器通信错误;40-机器人报错-参数错误;41-机器人报错-外部轴超出软限位错误;42-机器人警告-警告;
        43-机器人警告-安全门警告;44-机器人警告-运动警告;45-机器人警告-干涉区警告;46-机器人警告-安全墙警告;
        47-使能状态;48-断线自动抬升中;49-立方体1干涉警告;50-立方体2干涉警告;51-立方体3干涉警告;52-立方体4干涉警告;
        201-急停输出信号1-双通道; 202-急停输出信号2-双通道; 203-安全状态输出-双通道; 204-保护性停止状态输出-双通道; 205-机器人运动中-双通道;
        206-机器人缩减模式-双通道; 207-机器人非缩减模式-双通道;
        * @return 错误码
        */
        public int GetDOConfig(out int[] config)
        {
            config = new int[8];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0];
                object[] result = proxy.GetDOConfig(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetDOConfig fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 8; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 安全双通道CI功能配置
         * @param [in] ID 双通道ID; [0-3]
         * @param [in] config 功能配置; 0-无配置; 201-外部急停输入信号1; 202-外部急停输入信号2; 203-一级缩减模式; 204-二级缩减模式; 205-三级缩减模式;
                               206-常规停止; 207-安全墙1; 208-安全墙2; 209-安全墙3; 210-安全墙4; 211-安全墙5; 212-安全墙6; 213-安全墙7;
                               214-安全墙8; 215-安全停止重置;
         * @return 错误码
         */
        public int SetSafetyDIConfig(int ID, int config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetSafetyDIConfig(ID, config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetSafetyDIConfig fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 安全双通道CO功能配置
         * @param [in] ID 双通道ID; [0-3]
         * @param [in] config 功能配置; 0-无配置; 201-急停输出信号1; 202-急停输出信号2; 203-安全状态输出; 204-保护性停止状态输出; 205-机器人运动中;
                               206-机器人缩减模式; 207-机器人非缩减模式;
         * @return 错误码
         */
        public int SetSafetyDOConfig(int ID, int config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetSafetyDOConfig(ID, config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetSafetyDOConfig fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 切换手动高速模式
         * @param [in] state 0-退出手动高速；1-进入手动高速
         * @return 错误码
         */
        public int HiSpeedManualSwitch(int state)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.HiSpeedManualSwitch(state);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute HiSpeedManualSwitch fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置末端可配置End-CI端口功能
         * @param [in] config End CI0-CI1功能编码；
         * 0-无;1-拖动示教工具开关;2-点记录信号;3-手自动切换（脉冲信号）;4-TPD记录启动/停止;5-暂停运动;
            6-恢复运动;7-启动;8-停止;9-暂停/恢复;10-启动/停止;11-力传感器辅助拖动开启;12-力传感器辅助拖动关闭;
            13-力传感器辅助拖动开启/关闭;14-激光检测信号X;15-激光检测信号Y;16-PTP运动至作业原点;17-运动中断，根据信号停止当前运动;
            18-启动主程序;19-启动倒带;20-启动确认;21-恢复焊接;22-终止焊接;23-清除错误;24-手自动切换（高低电平）
            25-使能;26-去使能;27-使能/去使能;28-激光伺服跟踪启停信号;
         * @return 错误码
         */
        public int SetToolDIConfig(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetToolDIConfig(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetToolDIConfig fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取末端可配置End-CI端口功能
         * @param [out] config End CI0-CI1功能编码；
         * 0-无;1-拖动示教工具开关;2-点记录信号;3-手自动切换（脉冲信号）;4-TPD记录启动/停止;5-暂停运动;
            6-恢复运动;7-启动;8-停止;9-暂停/恢复;10-启动/停止;11-力传感器辅助拖动开启;12-力传感器辅助拖动关闭;
            13-力传感器辅助拖动开启/关闭;14-激光检测信号X;15-激光检测信号Y;16-PTP运动至作业原点;17-运动中断，根据信号停止当前运动;
            18-启动主程序;19-启动倒带;20-启动确认;21-恢复焊接;22-终止焊接;23-清除错误;24-手自动切换（高低电平）
            25-使能;26-去使能;27-使能/去使能;28-激光伺服跟踪启停信号;
         * @return 错误码
         */
        public int GetToolDIConfig(out int[] config)
        {
            config = new int[2];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0];
                object[] result = proxy.GetToolDIConfig(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetToolDIConfig fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 2; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置控制箱可配置CI有效状态
         * @param [in] config CI0-CI7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int SetDIConfigLevel(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetDIConfigLevel(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetDIConfigLevel fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取控制箱可配置CI有效状态
         * @param [out] config CI0-CI7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int GetDIConfigLevel(out int[] config)
        {
            config = new int[8];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0];
                object[] result = proxy.GetDIConfigLevel(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetDIConfigLevel fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 8; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置控制箱可配置CO有效状态
         * @param [in] config CO0-CO7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int SetDOConfigLevel(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetDOConfigLevel(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetDOConfigLevel fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取控制箱可配置CO有效状态
         * @param [out] config CO0-CO7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int GetDOConfigLevel(out int[] config)
        {
            config = new int[8];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0];
                object[] result = proxy.GetDOConfigLevel(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetDOConfigLevel fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 8; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置末端可配置CI有效状态
         * @param [in] config CI0-CI1端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int SetToolDIConfigLevel(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetToolDIConfigLevel(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetToolDIConfigLevel fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取末端可配置CI有效状态
         * @param [out] config CI0-CI1端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int GetToolDIConfigLevel(out int[] config)
        {
            config = new int[2];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0];
                object[] result = proxy.GetToolDIConfigLevel(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetToolDIConfigLevel fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 2; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置控制箱标准DI有效状态
         * @param [in] config DI0-DI7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int SetStandardDILevel(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetStandardDILevel(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetStandardDILevel fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取控制箱标准DI有效状态
         * @param [out] config DI0-DI7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int GetStandardDILevel(out int[] config)
        {
            config = new int[8];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0];
                object[] result = proxy.GetStandardDILevel(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetStandardDILevel fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 8; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置控制箱标准DO有效状态
         * @param [in] config DO0-DO7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int SetStandardDOLevel(int[] config)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.SetStandardDOLevel(config);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetStandardDOLevel fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取控制箱标准DO有效状态
         * @param [out] config DO0-DO7端口有效状态；0-高电平有效；1-低电平有效
         * @return 错误码
         */
        public int GetStandardDOLevel(out int[] config)
        {
            config = new int[8];
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int[] input = new int[0];
                object[] result = proxy.GetStandardDOLevel(input);
                int errcode = Convert.ToInt32(result[0]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute GetStandardDOLevel fail {errcode}");
                    return errcode;
                }

                for (int i = 0; i < 8; i++)
                {
                    config[i] = Convert.ToInt32(result[i + 1]);
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief UDP扩展轴定位完成时间设置
         * @param [in] time 定位完成时间[ms]
         * @return 错误码
         */
        public int SetExAxisCmdDoneTime(double time)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                double[] input = new double[] { time };
                int errcode = proxy.SetExAxisCmdDoneTime(input);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetExAxisCmdDoneTime fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 下载开放协议Lua文件
         * @param [in] fileName 开放协议文件名称“CtrlDev_XXX.lua”
         * @param [in] savePath 开放协议保存文件路径
         * @return 错误码
         */
        public int OpenLuaDownload(string fileName, string savePath)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            // 简单检查文件名
            if (string.IsNullOrEmpty(fileName) || !fileName.EndsWith(".lua"))
            {
                log?.LogError($"file name should be xxx.lua, current: {fileName}");
                return (int)RobotError.ERR_FILE_NAME; // 假设存在该错误码
            }

            try
            {
                string[] input = new string[] { fileName, savePath };
                int errcode = FileDownLoad(11, input[0], input[1]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute OpenLuaDownload fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch
            {
                log?.LogError("RPC exception");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 校验指令数据帧
         * @param [in] frame 发送数据帧字符串如：/f/bIII20III303III7IIIMode(0)III/b/f
         * @return 错误码
         */
        public static bool VerifyFrame(string frameStr)
        {
            // 基本长度和头尾检查
            if (string.IsNullOrEmpty(frameStr) || frameStr.Length < 20 ||
                !frameStr.StartsWith("/f/b") || !frameStr.EndsWith("/b/f"))
            {
                return false;
            }

            // 去掉头尾，获取中间数据
            string data = frameStr.Substring(4, frameStr.Length - 8);

            List<string> parts = new List<string>();
            int start = 0;

            // 循环查找前5个"III"分隔符
            for (int i = 0; i < 5; i++)
            {
                int pos = data.IndexOf("III", start);
                if (pos == -1)
                {
                    return false; // 缺少分隔符
                }
                // 添加当前字段（可能是空字符串）
                parts.Add(data.Substring(start, pos - start));
                start = pos + 3; // 跳过"III"
            }

            // 添加剩余部分（最后一个III之后的内容）
            parts.Add(data.Substring(start));

            // 必须正好有6个部分（包括开头的空字段和结尾的空字段）
            if (parts.Count != 6)
            {
                return false;
            }

            // 检查关键字段非空（索引1=count, 2=cmdID, 3=contentLen）
            if (string.IsNullOrEmpty(parts[1]) || string.IsNullOrEmpty(parts[2]) || string.IsNullOrEmpty(parts[3]))
            {
                return false;
            }

            // 尝试将contentLen转换为整数
            if (!int.TryParse(parts[3], out int contentLen))
            {
                return false;
            }

            // 验证内容长度与实际内容长度一致
            return contentLen == parts[4].Length;
        }
        /**
        * @brief UDP发送指令帧
        * @param [in] 指令帧
        * @return 错误码
        */
        public int SendUDPFrame(string frame)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            if (!VerifyFrame(frame))
            {
                return (int)RobotError.ERR_PARAM_VALUE;
            }

            udpCmdClient.SendFrame(frame);
            return 0;
        }
        /**
         * @brief 设置安全速度参数
         * @param [in] enable 0-关；1-手动模式启用；2-所有模式启用(不支持自动限速)
         * @param [in] maxTCPVel 限制最大TCP速度;[0-1000]mm/s
         * @param [in] strategy 超速后策略；0-停止报警；1-自动限速；2-停止报警并去使能
         * @param [in] maxJointVel 6个关节最大速度(°/s) 默认为45°/s
         * @return 错误码
         */
        public int SetVelReducePara(int enable, double maxTCPVel, int strategy, double[] maxJointVel = null)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (maxJointVel == null)
                maxJointVel = new double[] { 45.0, 45.0, 45.0, 45.0, 45.0, 45.0 };

            // 参数有效性检查（与 C++ 一致）
            if (enable == 2 && strategy == 1)
                return (int)RobotError.ERR_PARAM_VALUE;

            object[] input = new object[9]
            {
                enable, maxTCPVel, strategy,
                maxJointVel[0], maxJointVel[1], maxJointVel[2],
                maxJointVel[3], maxJointVel[4], maxJointVel[5]
            };
            try
            {
                int errcode = proxy.SetVelReducePara(input);
                if (errcode != 0)
                {
                    log?.LogError($"execute SetVelReducePara fail {errcode}");
                    return errcode;
                }
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief 定点摆动开始
         * @param [in] weaveNum 摆动编号[0-7]
         * @param [in] mode 0-工具坐标系；1-参考点
         * @param [in] refPoint 参考点笛卡尔坐标[x,y,z,a,b,c]
         * @param [in] weaveTime 摆动时间[s]
         * @return 错误码
         */
        public int OriginPointWeaveStart(int weaveNum, int mode, DescPose refPoint, double weaveTime)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            // 构建参数数组，顺序与 C++ 一致
            object[] input = new object[9]
            {
                weaveNum,
                mode,
                refPoint.tran.x,
                refPoint.tran.y,
                refPoint.tran.z,
                refPoint.rpy.rx,
                refPoint.rpy.ry,
                refPoint.rpy.rz,
                weaveTime
            };

            try
            {
                int errcode = proxy.OriginPointWeaveStart(input);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute OriginPointWeaveStart fail {errcode}");
                    return errcode;
                }

                // 检查机器人状态是否有错误
                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 定点摆动结束
         * @return 错误码
         */
        public int OriginPointWeaveEnd()
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                //object[] input = new object[1] { 0 };
                int errcode = proxy.OriginPointWeaveEnd();
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute OriginPointWeaveEnd fail {errcode}");
                    return errcode;
                }

                // 检查机器人状态是否有错误
                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        public void Sleep(int ms)
        {
            Thread.Sleep(ms);
        }

        /**
         * @brief 设置用户自定义机器人末端灯色
         * @param [in] r 末端红灯控制；0-灭；1-亮
         * @param [in] g 末端绿灯控制；0-灭；1-亮
         * @param [in] b 末端蓝灯控制；0-灭；1-亮
         * @return 错误码
         */
        public int SetUserLEDColor(bool r, bool g, bool b)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            // 将 bool 转换为 0/1 整数
            object[] input = new object[3] { r ? 1 : 0, g ? 1 : 0, b ? 1 : 0 };

            try
            {
                int errcode = proxy.SetUserLEDColor((int)input[0], (int)input[1], (int)input[2]);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute SetUserLEDColor fail {errcode}");
                    return errcode;
                }

                // 检查机器人状态是否有错误（与 SetVelReducePara 逻辑一致）
                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 删除开放协议Lua文件
         * @param [in] fileName 要删除的开放协议lua文件名“CtrlDev_XXX.lua”
         * @return 错误码
         */
        public int OpenLuaDelete(string fileName)
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.FileDelete(11, fileName);
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute OpenLuaDelete fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
        /**
         * @brief 删除所有开放协议Lua文件
         * @return 错误码
         */
        public int AllOpenLuaDelete()
        {
            if (IsSockComError())
                return g_sock_com_err;

            if (GetSafetyCode() != 0)
                return GetSafetyCode();

            try
            {
                int errcode = proxy.FileDelete(12, "openluas");
                if (errcode != 0)
                {
                    Console.WriteLine($"errcode : {errcode}");
                    log?.LogError($"execute OpenLuaDelete fail {errcode}");
                    return errcode;
                }

                if ((robot_state_pkg.main_code != 0 || robot_state_pkg.sub_code != 0) && errcode == 0)
                    errcode = 14;

                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  关节空间速度伺服模式运动
         * @param  [in] joint_pos  6个目标关节速度,单位deg/s
         * @param  [in] axisPos  4个外部轴速度,单位deg/s
         * @param  [in] acc  加速度百分比，范围[0~100],暂不开放，默认为0
         * @param  [in] vel  速度百分比，范围[0~100]，暂不开放，默认为0
         * @param  [in] cmdT  指令下发周期，单位s，建议范围[0.001~0.0016]
         * @param  [in] filterT 滤波时间，单位s，暂不开放，默认为0
         * @param  [in] gain  目标位置的比例放大器，暂不开放，默认为0
         * @param  [in] id servoJ指令ID,默认为0
         * @param[in] comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
         * @return  错误码
         */
        public int ServoJV(double[] joint_vel, double[] exis_vel, float acc, float vel, float cmdT, float filterT, float gain, int id = 0, int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {

                    int rtn = proxy.ServoJV(joint_vel, exis_vel, acc, vel, cmdT, filterT, gain, id);
                    log?.LogInfo($"ServoJV() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    // 格式化数组为字符串，保留3位小数
                    string jointVelStr = FormatDoubleArray(joint_vel, 3);
                    string exisVelStr = FormatDoubleArray(exis_vel, 3);

                    // 构建命令字符串
                    string cmdStr = $"ServoJV({jointVelStr},{exisVelStr},{acc:F3},{vel:F3},{cmdT:F3},{filterT:F3},{gain:F3},{id})";

                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 1337,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoJ UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoJ invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 关节MIT控制开始
         * @param [in]  comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
         * @return  错误码
         */
        public int ServoMITStart(int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    int rtn = proxy.ServoMITStart();
                    log?.LogInfo($"ServoMITStart() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    string cmdStr = "ServoMITStart()";
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 1334,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoMITStart UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoJTStart invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
         * @brief 关节MIT控制结束
         * @param [in]  comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
         * @return  错误码
         */
        public int ServoMITEnd(int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {
                return GetSafetyCode();
            }

            try
            {
                if (comType == 0)
                {
                    int rtn = proxy.ServoMITEnd();
                    log?.LogInfo($"ServoMITEnd() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    string cmdStr = "ServoMITEnd()";
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,
                        cmdID = 1335,
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };
                    string frameStr = FrameHandle.PackFrame(frame);
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoMITEnd UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }
                    return 0;
                }
                else
                {
                    log?.LogError($"ServoMITEnd invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief 关节MIT控制
        * @param [in] posGain j1~j6关节位置增益
        * @param [in] desPos j1~j6关节期望位置 单位:deg
        * @param [in] velGain j1~j6关节速度增益
        * @param [in] desVel j1~j6关节期望速度 单位:deg/s
        * @param [in] torque_ff j1~j6前馈力矩 单位:Nm
        * @param [in] interval 指令周期，单位s，范围[0.001~0.008]
        * @param [in]  comType 指令下发类型；0-xmlrpc；1-UDP(对应机器人20007端口)
        * @return 错误码
        */
        public int ServoMIT(double[] posGain, double[] desPos, double[] velGain, double[] desVel, double[] torque_ff, double interval, int comType = 0)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                if (comType == 0)
                {
                    // XML-RPC 方式
                    int rtn = proxy.ServoMIT(posGain, desPos, velGain, desVel, torque_ff, interval);
                    log?.LogInfo($"ServoMIT() : {rtn}");
                    return rtn;
                }
                else if (comType == 1)
                {
                    // UDP 方式
                    // 格式化数组为字符串，保留3位小数
                    string posGain_str = FormatDoubleArray(posGain, 3);
                    string desPos_str = FormatDoubleArray(desPos, 3);
                    string velGain_str = FormatDoubleArray(velGain, 3);
                    string desVel_str = FormatDoubleArray(desVel, 3);
                    string torque_ff_str = FormatDoubleArray(torque_ff, 3);


                    // 构建命令字符串
                    string cmdStr = $"ServoMIT({posGain_str},{desPos_str},{velGain_str},{desVel_str},{torque_ff_str},{interval:F3})";

                    // 构造帧
                    FRAME frame = new FRAME
                    {
                        count = frameCnt++,            // 帧计数自增
                        cmdID = 1336,                   // 命令ID固定为1200
                        content = cmdStr,
                        contentLen = cmdStr.Length,
                        head = "/f/b",
                        tail = "/b/f"
                    };

                    string frameStr = FrameHandle.PackFrame(frame);

                    // 通过UDP客户端发送
                    int sendResult = udpCmdClient.SendFrame(frameStr);
                    if (sendResult != 0)
                    {
                        log?.LogError($"ServoJT UDP send failed: {sendResult}");
                        return (int)RobotError.ERR_SOCKET_SEND_FAILED;
                    }

                    // UDP发送成功即返回0（不等待响应）
                    return 0;
                }
                else
                {
                    // 不支持的通信类型
                    log?.LogError($"ServoJT invalid comType: {comType}");
                    return (int)RobotError.ERR_PARAM_VALUE;
                }
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    log?.LogError($"RPC exception: {ex.Message}");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 写入激光焊机10个工艺组中某一个的配置参数并配置给焊机
         * @param[in] io_type 通信类型 0-IO 1-UDP
         * @param[in] num 需要设置的组号（1~10）
         * @param[in] scanSpeed 扫描速度
         * @param[in] scanWidth 扫描宽度
         * @param[in] peakPower 峰值功率
         * @param[in] dutyCycle 占空比
         * @param[in] freq 频率
         * @return 错误码
         */
        public int SetLaserWeldingParam(int io_type, int num, int scanSpeed, int scanWidth, int peakPower, int dutyCycle, int freq)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingParam(io_type, num, scanSpeed, scanWidth, peakPower, dutyCycle, freq);
                log?.LogInfo($"SetLaserWeldingParam() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingParam: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置激光焊机开启关闭
         * @param[in] io_type 通信类型 0-IO 1-UDP
         * @param[in] status 控制字 0-收光 1-出光
         * @param[in] max_waittime 最大等待时间
         * @return 错误码
         */
        public int SetLaserWeldingStartEnd(int io_type, int status, int max_waittime)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingStartEnd(io_type, status, max_waittime);
                log?.LogInfo($"SetLaserWeldingStartEnd() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingStartEnd: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊机使能去使能
         * @param[in] io_type 通信类型 0-IO 1-UDP
         * @param[in] status 0-去使能 1-使能
         * @return 错误码
         */
        public int SetLaserWeldingEnable(int io_type, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingEnable(io_type, status);
                log?.LogInfo($"SetLaserWeldingEnable() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingEnable: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊机故障复位
         * @param[in] io_type 通信类型 0-IO 1-UDP
         * @param[in] status 控制字 0-无效 1-故障复位
         * @return 错误码
         */
        public int ResetLaserWeldingErr(int io_type, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.ResetLaserWeldingErr(io_type, status);
                log?.LogInfo($"ResetLaserWeldingErr() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in ResetLaserWeldingErr: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取激光焊机运行状态
         * @param[in] io_type 通信类型 0-IO 1-UDP
         * @param[out] status 控制字 0-停机 1-运行
         * @return 错误码
         */
        public int GetLaserWeldingRunningState(int io_type, ref int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetLaserWeldingRunningState(io_type);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    log?.LogError($"Execute GetLaserWeldingRunningState fail: {errcode}");
                    return errcode;
                }
                else
                {
                    status = (int)result[1];
                    log?.LogInfo($"GetLaserWeldingRunningState executed successfully: {errcode}");
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception in GetLaserWeldingRunningState: {ex.Message}");
                
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取激光焊机故障状态
         * @param[in] io_type 通信类型 0-IO 1-UDP
         * @param[out] status 0-无故障 1-存在故障
         * @return 错误码
         */
        public int GetLaserWeldingErrState(int io_type, ref int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetLaserWeldingErrState(io_type);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    log?.LogError($"Execute GetLaserWeldingErrState fail: {errcode}");
                    
                    return errcode;
                }
                else
                {
                    status = (int)result[1];

                    log?.LogInfo($"GetLaserWeldingErrState executed successfully: {errcode}");
                    return errcode;
                }
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception in GetLaserWeldingErrState: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取激光焊机10个工艺组中某一个的配置参数
         * @param[in] num 需要设置的组号（1~10）
         * @param[out] scanSpeed 扫描速度
         * @param[out] scanWidth 扫描宽度
         * @param[out] peakPower 峰值功率
         * @param[out] dutyCycle 占空比
         * @param[out] freq 频率
         * @return 错误码
         */
        public int GetLaserWeldingParamTarget(int num, ref int scanSpeed, ref int scanWidth, ref int peakPower, ref int dutyCycle, ref int freq)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetLaserWeldingParamTarget(num);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    log?.LogError($"Execute GetLaserWeldingParamTarget fail: {errcode}");
                    return errcode;
                }
                else
                {
                    scanSpeed = (int)result[1];
                    scanWidth = (int)result[2];
                    peakPower = (int)result[3];
                    dutyCycle = (int)result[4];
                    freq = (int)result[5];

                    log?.LogInfo($"GetLaserWeldingParamTarget executed successfully: {errcode}");

                    return errcode;
                }
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception in GetLaserWeldingParamTarget: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取当前激光焊机生效的配置参数
         * @param[in] io_type 通信类型 0-IO 1-UDP
         * @param[out] scanSpeed 扫描速度
         * @param[out] scanWidth 扫描宽度
         * @param[out] peakPower 峰值功率
         * @param[out] dutyCycle 占空比
         * @param[out] freq 频率
         * @return 错误码
         */
        public int GetLaserWeldingParamActual(int io_type, ref int scanSpeed, ref int scanWidth, ref int peakPower, ref int dutyCycle, ref int freq)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetLaserWeldingParamActual(io_type);

                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    log?.LogError($"Execute GetLaserWeldingParamActual fail: {errcode}");
                    return errcode;
                }
                else
                {
                    scanSpeed = (int)result[1];
                    scanWidth = (int)result[2];
                    peakPower = (int)result[3];
                    dutyCycle = (int)result[4];
                    freq = (int)result[5];

                    log?.LogInfo($"GetLaserWeldingParamActual executed successfully: {errcode}");

                    return errcode;
                }
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception in GetLaserWeldingParamActual: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊机设置扩展IO，使能的DO端口
         * @param[in] ctrlModeDONum 激光焊机使能的扩展DO端口号
         * @return 错误码
         */
        public int SetLaserWeldingEnableExtDoNum(int ctrlModeDONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingEnableExtDoNum(ctrlModeDONum);
                log?.LogInfo($"ResetLaserWeldingErr() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingEnableExtDoNum: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊机设置扩展IO，启动的DO端口
         * @param[in] ctrlModeDONum 激光焊机启动（出光收光）的扩展DO端口号
         * @return 错误码
         */
        public int SetLaserWeldingStartExtDoNum(int ctrlModeDONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingStartExtDoNum(ctrlModeDONum);
                log?.LogInfo($"ResetLaserWeldingErr() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingStartExtDoNum: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激光焊机设置扩展IO，故障复位的DO端口
         * @param[in] ctrlModeDONum 激光焊机故障复位的扩展DO端口号
         * @return 错误码
         */
        public int SetLaserWeldingErrResetExtDoNum(int ctrlModeDONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingErrResetExtDoNum(ctrlModeDONum);
                log?.LogInfo($"ResetLaserWeldingErr() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingErrResetExtDoNum: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 配置激光焊机运行状态（出光状态）扩展DI
         * @param[in] diNum 配置激光焊机运行状态（出光状态）扩展DI端口
         * @return 错误码
         */
        public int SetLaserWeldingRunningStateExtDiNum(int diNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingRunningStateExtDiNum(diNum);
                log?.LogInfo($"ResetLaserWeldingErr() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingRunningStateExtDiNum: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 配置激光焊机故障状态扩展DI
         * @param[in] diNum 配置激光焊机故障状态扩展DI端口
         * @return 错误码
         */
        public int SetLaserWeldingErrStateExtDiNum(int diNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetLaserWeldingErrStateExtDiNum(diNum);
                log?.LogInfo($"ResetLaserWeldingErr() : {rtn}");
                return rtn;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogError($"RPC exception in SetLaserWeldingErrStateExtDiNum: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief  控制灵巧手运动
         * @param  [in] idstart  起始从站号
         * @param  [in] slaveNum  数量
         * @param  [in] pos[16]  位置(-360~360) 
         * @param  [in] speed[16]  速度百分比，范围[0~100]
         * @param  [in] force[16]  力矩百分比，范围[0~100]
         * @param  [in] max_time  最大等待时间，范围[0~30000]，单位ms
         * @return  错误码
         */
        public int SetDexterousHandsMove(int idstart, int slaveNum, double[] pos, int[] speed, int[] force, int max_time)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.SetDexterousHandsMove(idstart, slaveNum, pos, speed, force, max_time);
                if (log != null)
                {
                    log.LogInfo($"SetDexterousHandsMove({idstart},{slaveNum},{pos[0]},{speed[0]},{force[0]},{max_time}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  控制灵巧手复位激活
         * @param  [in] id  从站号
         * @param  [in] act  0-复位 1-激活
         * @return  错误码
         */
        public int SetDexterousHandsAct(int id, int act)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.SetDexterousHandsAct(id, act);
                if (log != null)
                {
                    log.LogInfo($"SetDexterousHandsAct({id},{act}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief  清除灵巧手错误
         * @return  错误码
         */
        public int ClearDexterousHandsError()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (GetSafetyCode() != 0)
            {

                return GetSafetyCode();
            }
            try
            {
                int rtn = proxy.ClearDexterousHandsError();
                if (log != null)
                {
                    log.LogInfo($"ClearDexterousHandsError() : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }

        }

        /**
         * @brief 设置启用灵巧手动作控制功能
         * @param [in] id 灵巧手从站编号
         * @param [in] 0-夹持触发、1-夹爪初始化、2-位置设置、3-速度设置、4-力矩设置、6-读夹爪状态、7-读初始化状态、8-读故障码、9-读位置、10-读速度、11-读力矩、12-旋转圈数设置、13-旋转速度设置、14-旋转力矩设置、15-读旋转夹爪状态、16-读旋转初始化状态、17-读旋转圈数、18-读旋转速度、19-读旋转力矩、20-多轴同步运动设置、21-故障清除指令、22-单轴运行状态、23-所有轴运行状态
         * @return  错误码
         */
        public int SetDexterousHandsFunc(int id, int[] func)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetDexterousHandsFunc(id, func);
                if (log != null)
                {
                    log.LogInfo($"SetDexterousHandsFunc(id:{id}; func:{func[0]},{func[1]}, {func[2]}, {func[3]}, {func[4]}, {func[5]}, {func[6]}, {func[7]}, {func[8]}, {func[9]}, {func[10]}, {func[11]}, {func[12]}, {func[13]}, {func[14]}, {func[15]},{func[16]},{func[17]},{func[18]},{func[19]},{func[20]},{func[21]},{func[22]},{func[23]},{func[24]},{func[25]},{func[26]},{func[27]},{func[28]},{func[29]},{func[30]},{func[31]}) : {rtn}");
                }
                return rtn;
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取启用灵巧手动作控制功能
        * @param [in] id 灵巧手设备编号
        * @param [out]0-夹持触发、1-夹爪初始化、2-位置设置、3-速度设置、4-力矩设置、6-读夹爪状态、7-读初始化状态、8-读故障码、9-读位置、10-读速度、11-读力矩、12-旋转圈数设置、13-旋转速度设置、14-旋转力矩设置、15-读旋转夹爪状态、16-读旋转初始化状态、17-读旋转圈数、18-读旋转速度、19-读旋转力矩、20-多轴同步运动设置、21-故障清除指令、22-单轴运行状态、23-所有轴运行状态
        */
        public int GetDexterousHandsFunc(int id, ref int[] func)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                string resultStr = "";
                object[] result = proxy.GetDexterousHandsFunc(id);
                if ((int)result[0] == 0)
                {
                    resultStr = (string)result[1];
                    string[] parS = resultStr.Split(',');
                    if (parS.Length != 32)
                    {
                        log.LogError("GetDexterousHandsFunc fail");
                        return -1;
                    }
                    for (int i = 0; i < 32; i++)
                    {
                        func[i] = int.Parse(parS[i]);
                    }
                    if (log != null)
                    {
                        log.LogInfo($"GetDexterousHandsFunc({id},{func[0]},{func[1]}, {func[2]}, {func[3]}, {func[4]}, {func[5]}, {func[6]}, {func[7]}, {func[8]}, {func[9]}, {func[10]}, {func[11]}, {func[12]}, {func[13]}, {func[14]}, {func[15]},{func[16]},{func[17]},{func[18]},{func[19]},{func[20]},{func[21]},{func[22]},{func[23]},{func[24]},{func[25]},{func[26]},{func[27]},{func[28]},{func[29]},{func[30]},{func[31]}) : {(int)result[0]}");
                    }
                    return (int)result[0];
                }
                if (log != null)
                {
                    log.LogInfo($"GetAxleLuaGripperFunc(ref {resultStr}) : {(int)result[0]}");
                }
                return (int)result[0];
            }
            catch (Exception ex)
            {
                if (IsSockComError())
                {
                    if (log != null)
                    {
                        log.LogError($"RPC exception: {ex.Message}");
                    }
                    return g_sock_com_err;
                }
                if (log != null)
                {
                    log.LogWarn($"RPC non-communication exception: {ex.Message}");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }


        /**
        * @brief  设置摆动结束回周期零点
        * @param [in] flag 摆动结束是否回周期零点；0-不回周期零点；1-回周期零点
        * @return  错误码
        */
        public int SetWeavebackCenterConfig(int flag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                int rtn = proxy.SetWeavebackCenterConfig(flag);

                if (log != null)
                {
                    log.LogInfo($"SetWeavebackCenterConfig({flag}): {rtn}");
                }
                return rtn;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief  获取摆动结束回周期零点参数
        * @param [out] flag 摆动结束是否回周期零点；0-不回周期零点；1-回周期零点
        * @return  错误码
        */
        public int GetWeavebackCenterConfig(ref int flag)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetWeavebackCenterConfig();
                int errcode = (int)result[0];
                if (errcode == 0 && result.Length >= 2)
                {
                    flag = (int)result[1];
                }
                else
                {
                    if (log != null)
                    {
                        log.LogError($"GetWeavebackCenterConfig fail {errcode}");
                    }
                }

                if (log != null)
                {
                    log.LogInfo($"GetWeavebackCenterConfig: flag={flag}, errcode={errcode}");
                }
                return errcode;
            }
            catch
            {
                if (log != null)
                {
                    log.LogError("RPC exception");
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief  设置摆动实时偏移
        * @param [in] offset 实时偏移量[mm、°]
        * @return  错误码
        */
        public int SetWeaveOffsetRT(DescPose offset)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            while (is_sendcmd == true)
            {
                Thread.Sleep(10);
            }

            string content = string.Format("SetWeaveOffsetRT({0},{1},{2},{3},{4},{5})",
                offset.tran.x, offset.tran.y, offset.tran.z,
                offset.rpy.rx, offset.rpy.ry, offset.rpy.rz);
            g_sendbuf = string.Format("/f/bIII{0}III1368III{1}III{2}III/b/f",
                frameCnt++, content.Length, content);

            is_sendcmd = true;
            log?.LogInfo("SetWeaveOffsetRT()");
            return 0;
        }

        /**
        * @brief  设置运动实时偏移
        * @param [in] mode 偏移坐标系；0-工件坐标系；1-基坐标系；2-工具坐标系；3-摆动坐标系
        * @param [in] offset 实时偏移量[mm，°]
        * @return  错误码
        */
        public int SetCartOffsetRT(int mode, DescPose offset)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            string content = string.Format(CultureInfo.InvariantCulture,
                "SetCartOffsetRT({0},{1:F6},{2:F6},{3:F6},{4:F6},{5:F6},{6:F6})",
                mode, offset.tran.x, offset.tran.y, offset.tran.z,
                offset.rpy.rx, offset.rpy.ry, offset.rpy.rz);
            string frameStr = string.Format("/f/bIII{0}III1368III{1}III{2}III/b/f",
                frameCnt++, content.Length, content);

            log?.LogInfo($"SetCartOffsetRT({mode})");
            return SendTCPFrame(frameStr);
        }

        /**
        * @brief  设置速度(指令帧，低延迟)
        * @param [in] vel 速度百分比，范围[0~100]
        * @return  错误码
        */
        public int SetSpeedInstant(int vel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            while (is_sendcmd == true)
            {
                Thread.Sleep(10);
            }

            string content = string.Format("SetSpeed({0})", vel);
            g_sendbuf = string.Format("/f/bIII{0}III983III{1}III{2}III/b/f",
                frameCnt++, content.Length, content);

            is_sendcmd = true;
            log?.LogInfo($"SetSpeedInstant({vel})");
            return 0;
        }

        /**
        * @brief  即时设置物理速度(指令帧，低延迟)
        * @param [in] speed 物理速度值, mm/s
        * @return  错误码
        */
        public int SetPhySpeedInstant(double speed)
        {
            string content = string.Format("SetPhySpeed({0})", speed);
            string frameStr = string.Format("/f/bIII{0}III983III{1}III{2}III/b/f",
                frameCnt++, content.Length, content);

            log?.LogInfo($"SetPhySpeedInstant({speed})");
            return SendTCPFrame(frameStr);
        }

        /**
         * @brief 获取当前上位机系统时间并发送给机器人，同步系统时间（由于QNX系统限制，同步精度为分钟级）
         * @return 错误码
         */
        public int SetRobottime()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            while (is_sendcmd == true)
            {
                Thread.Sleep(10);
            }

            DateTime now = DateTime.Now;
            string dateStr = now.ToString("dd MM yyyy");
            string timeStr = now.ToString("HHmm");

            string command = $"SetQNXSystemTime(\"{dateStr}\",\"{timeStr}\")";
            g_sendbuf = $"/f/bIII{frameCnt++}III343III{command.Length}III{command}III/b/f";
            is_sendcmd = true;
            log?.LogInfo($"SetRobottime() : {g_sendbuf}");
            return 0;
        }

        // ==================== 4.0.2 焊接参数接口 ====================

        /**
         * @brief 设置焊接类型
         * @param [in] type 0-电弧焊；1-激光焊
         * @return 错误码
         */
        public int SetWeldType(int type)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldType(type);
                log?.LogInfo($"SetWeldType({type}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置焊机厂商
         * @param [in] value 101-麦格米特；102-OTC；103-松下；104-米勒；1001-everlast激光焊
         * @return 错误码
         */
        public int SetWeldCompany(int value)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldCompany(value);
                log?.LogInfo($"SetWeldCompany({value}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置送丝速度
         * @param [in] io_type 0-IO；1-UDP；2-modbusTCP
         * @param [in] status 送丝速度值
         * @return 错误码
         */
        public int SetWeldWFS(int io_type, double status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldWFS(io_type, status);
                log?.LogInfo($"SetWeldWFS({io_type},{status}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置焊接弧长
         * @param [in] io_type 0-IO；1-UDP；2-modbusTCP
         * @param [in] status 弧长
         * @return 错误码
         */
        public int SetWeldArcLen(int io_type, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldArcLen(io_type, status);
                log?.LogInfo($"SetWeldArcLen({io_type},{status}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置电弧控制值
         * @param [in] io_type 0-IO；1-UDP；2-modbusTCP
         * @param [in] status 电弧控制值
         * @return 错误码
         */
        public int SetWeldArcCtrl(int io_type, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldArcCtrl(io_type, status);
                log?.LogInfo($"SetWeldArcCtrl({io_type},{status}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置程序槽号
         * @param [in] io_type 0-IO；1-UDP；2-modbusTCP
         * @param [in] status 程序槽号值
         * @return 错误码
         */
        public int SetWeldSlot(int io_type, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldSlot(io_type, status);
                log?.LogInfo($"SetWeldSlot({io_type},{status}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置"禁止焊接"DO
         * @param [in] io_type 0-IO；1-UDP；2-modbusTCP
         * @param [in] status 0-关闭"禁止焊接"；1-开启"禁止焊接"
         * @return 错误码
         */
        public int SetWeldDisable(int io_type, int status)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldDisable(io_type, status);
                log?.LogInfo($"SetWeldDisable({io_type},{status}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置送丝速度UDP自定义控制字序号
         * @param [in] udpNum UDP自定义控制字序号，默认44
         * @return 错误码
         */
        public int SetweldWFSUdpNum(int udpNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetweldWFSUdpNum(udpNum);
                log?.LogInfo($"SetweldWFSUdpNum({udpNum}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置弧长UDP自定义控制字序号
         * @param [in] udpNum UDP自定义控制字序号，默认45
         * @return 错误码
         */
        public int SetWeldArcLenUdpNum(int udpNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldArcLenUdpNum(udpNum);
                log?.LogInfo($"SetWeldArcLenUdpNum({udpNum}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置电弧控制UDP自定义控制字序号
         * @param [in] udpNum UDP自定义控制字序号，默认46
         * @return 错误码
         */
        public int SetWeldArcCtrlUdpNum(int udpNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldArcCtrlUdpNum(udpNum);
                log?.LogInfo($"SetWeldArcCtrlUdpNum({udpNum}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置程序槽号UDP自定义控制字序号
         * @param [in] udpNum UDP自定义控制字序号，默认47
         * @return 错误码
         */
        public int SetWeldSlotUdpNum(int udpNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldSlotUdpNum(udpNum);
                log?.LogInfo($"SetWeldSlotUdpNum({udpNum}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置"禁止焊接"UDP扩展DO序号
         * @param [in] DONum UDP扩展DO序号，默认18
         * @return 错误码
         */
        public int SetWeldDisableExtDoNum(int DONum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldDisableExtDoNum(DONum);
                log?.LogInfo($"SetWeldDisableExtDoNum({DONum}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置"协同状态"UDP扩展DI序号
         * @param [in] DINum UDP扩展DI序号，默认-1不启用
         * @return 错误码
         */
        public int SetWeldSynStateExtDINum(int DINum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldSynStateExtDINum(DINum);
                log?.LogInfo($"SetWeldSynStateExtDINum({DINum}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取"协同状态"
         * @param [in] io_type 0-IO；1-UDP；2-modbusTCP
         * @param [out] synState 0-非协同；1-协同
         * @return 错误码
         */
        public int GetWeldSynState(int io_type, ref int synState)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }

            try
            {
                object[] result = proxy.GetWeldSynState(io_type);
                int errcode = (int)result[0];
                if (errcode != 0)
                {
                    log?.LogError($"Execute GetWeldSynState fail: {errcode}");
                    return errcode;
                }
                synState = (int)result[1];
                log?.LogInfo($"GetWeldSynState({io_type}) : {synState}");
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception in GetWeldSynState: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置"送丝速度"UDP自定义状态字序号
         * @param [in] udpNum UDP自定义状态字序号，默认47
         * @return 错误码
         */
        public int SetWeldWfsFeedbackUdpNum(int udpNum)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetWeldWfsFeedbackUdpNum(udpNum);
                log?.LogInfo($"SetWeldWfsFeedbackUdpNum({udpNum}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
        * @brief 获取"送丝速度"当前值
        * @param [in] io_type 0-IO；1-UDP；2-modbusTCP
        * @param [out] weldWfsFdbk 当前送丝速度
        * @return 错误码
        */
        public int GetWeldWfsFeedback(int io_type, ref double weldWfsFdbk)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetWeldWfsFeedback(io_type);
                int errcode = 0;
                // 服务端返回 [errcode, value] 时按两段解析；仅返回数值时按成功处理
                if (result.Length >= 2)
                {
                    errcode = Convert.ToInt32(result[0]);
                    if (errcode == 0)
                    {
                        weldWfsFdbk = Convert.ToDouble(result[1]);
                    }
                }
                else if (result.Length == 1)
                {
                    weldWfsFdbk = Convert.ToDouble(result[0]);
                }
                log?.LogInfo($"GetWeldWfsFeedback({io_type}, ref {weldWfsFdbk}) : {errcode}");
                return errcode;
            }
            catch (Exception ex)
            {
                log?.LogError($"RPC exception in GetWeldWfsFeedback: {ex.Message}");
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        // ==================== 4.0.2 末端吸盘接口 ====================

        /**
         * @brief 设置启用末端吸盘动作控制功能码
         * @param [in] id 站号
         * @param [in] func 功能码数组，长度16，下标0~15对应Bit0~Bit15：
         * 0-吸盘初始化；1-设置通道一最大真空度；2-设置通道一最小真空度；
         * 3-设置通道二最大真空度；4-设置通道二最小真空度；5-读通道一状态；6-读通道二状态；
         * 7-读初始化状态；8-读故障码；9-读通道一实际真空度；10-读通道二实际真空度；
         * 11-通道一控制使能；12-通道二控制使能；
         * 每项 0-不启用；1-启用
         * @return 错误码
         */
        public int SetAxleSuckerFunc(int id, int[] func)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (func == null || func.Length == 0 || func.Length > 16)
            {
                log?.LogError("SetAxleSuckerFunc invalid func array, length must be 1~16");
                return (int)RobotError.ERR_PARAM_NUM;
            }
            try
            {
                int rtn = proxy.SetAxleSuckerFunc(id, func);
                log?.LogInfo($"SetAxleSuckerFunc({id}, func[16]) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取末端吸盘动作控制功能码
         * @param [in] id 站号
         * @param [out] func 功能码数组，长度16，下标0~15对应Bit0~Bit15，含义同 SetAxleSuckerFunc
         * @return 错误码
         */
        public int GetAxleSuckerFunc(int id, ref int[] func)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (func == null || func.Length < 16)
            {
                log?.LogError("GetAxleSuckerFunc invalid func array, length must be at least 16");
                return (int)RobotError.ERR_PARAM_NUM;
            }
            try
            {
                object[] result = proxy.GetAxleSuckerFunc(id);
                int errcode = (int)result[0];
                if (errcode == 0)
                {
                    string resultStr = (string)result[1];
                    string[] items = resultStr.Split(',');
                    if (items.Length != 16)
                    {
                        log?.LogError($"GetAxleSuckerFunc size fail: {items.Length}");
                        return -1;
                    }
                    for (int i = 0; i < 16; i++)
                    {
                        func[i] = int.Parse(items[i]);
                    }
                }
                log?.LogInfo($"GetAxleSuckerFunc({id}, ref func[16]) : {errcode}");
                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置末端吸盘控制参数
         * @param [in] id 站号
         * @param [in] channel 通道使能，长度4：channel[0]=1-使能，0-不使能（下标0-3对应通道1-通道4）
         * @param [in] minPress 最小真空度，长度4
         * @param [in] maxPress 最大真空度（吸盘错误码），长度4
         * @param [in] time 超时时间(ms)
         * @return 错误码
         */
        public int SetAxleSuckerCtrl(int id, int[] channel, int[] minPress, int[] maxPress, int time)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            if (channel == null || minPress == null || maxPress == null ||
                channel.Length < 4 || minPress.Length < 4 || maxPress.Length < 4)
            {
                log?.LogError("SetAxleSuckerCtrl invalid array, each array length must be at least 4");
                return (int)RobotError.ERR_PARAM_NUM;
            }
            try
            {
                int rtn = proxy.SetAxleSuckerCtrl(id, channel, minPress, maxPress, time);
                log?.LogInfo($"SetAxleSuckerCtrl({id},...,{time}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 激活/复位吸盘
         * @param [in] id 站号
         * @param [in] act 1-激活；0-复位
         * @return 错误码
         */
        public int SetAxleSuckerAct(int id, int act)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetAxleSuckerAct(id, act);
                log?.LogInfo($"SetAxleSuckerAct({id},{act}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取末端吸盘状态
         * @param [in] channel 吸盘通道；0-3（对应通道1-通道4）
         * @param [out] enable 激活状态
         * @param [out] done 吸附完成状态
         * @param [out] vacuumValue 真空度
         * @param [out] error 吸盘错误码
         * @return 错误码
         */
        public int GetAxleSuckerState(int channel, ref int enable, ref int done, ref int vacuumValue, ref int error)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetAxleSuckerState(channel);
                int errcode = (int)result[0];
                if (errcode == 0)
                {
                    enable = (int)result[1];
                    done = (int)result[2];
                    vacuumValue = (int)result[3];
                    error = (int)result[4];
                }
                log?.LogInfo($"GetAxleSuckerState({channel}, ref {enable}, ref {done}, ref {vacuumValue}, ref {error}) : {errcode}");
                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 等待末端吸盘吸附完成信号
         * @param [in] channel 吸盘通道；0-3（对应通道1-通道4）
         * @param [in] timeout 超时时间(ms)，-1 表示永远等待
         * @param [in] state 状态：0-未吸附物体；1-吸附物体；2-物体脱落
         * @param [in] strategy 超时策略：0-报错停止；1-继续运行
         * @return 错误码
         */
        public int WaitAxleSuckerState(int channel, int timeout, int state, int strategy)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.WaitAxleSuckerState(channel, timeout, state, strategy);
                log?.LogInfo($"WaitAxleSuckerState({channel},{timeout},{state},{strategy}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        // ==================== 4.0.3 打磨参数接口 ====================

        /**
         * @brief 设置打磨工具使能状态
         * @param [in] state 0-不使能；1-使能
         * @return 错误码
         */
        public int PolishingDeviceEnable(int state)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingDeviceEnable(state);
                log?.LogInfo($"PolishingDeviceEnable({state}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 清除打磨工具错误
         * @return 错误码
         */
        public int PolishingClearError()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingClearError();
                log?.LogInfo($"PolishingClearError() : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 打磨工具力矩传感器清零
         * @return 错误码
         */
        public int PolishingTorqueSensorReset()
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingTorqueSensorReset();
                log?.LogInfo($"PolishingTorqueSensorReset() : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置打磨目标速度
         * @param [in] vel 目标速度值（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int PolishingSetTargetVelocity(int vel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingSetTargetVelocity(vel);
                log?.LogInfo($"PolishingSetTargetVelocity({vel}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置目标打磨接触力
         * @param [in] vel 目标打磨接触力（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int PolishingSetTargetTorque(int vel)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingSetTargetTorque(vel);
                log?.LogInfo($"PolishingSetTargetTorque({vel}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置打磨目标伸出距离
         * @param [in] pos 目标位置（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int PolishingSetTargetPosition(int pos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingSetTargetPosition(pos);
                log?.LogInfo($"PolishingSetTargetPosition({pos}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置打磨头控制模式
         * @param [in] mode 控制模式（透传，数值含义由打磨头决定）
         * @return 错误码
         */
        public int PolishingSetOperationMode(int mode)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingSetOperationMode(mode);
                log?.LogInfo($"PolishingSetOperationMode({mode}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 打磨头设置目标接触力
         * @param [in] value 目标接触力（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int PolishingSetTargetTouchForce(int value)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingSetTargetTouchForce(value);
                log?.LogInfo($"PolishingSetTargetTouchForce({value}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 打磨头设置接触力至设定力过渡时间
         * @param [in] value 时间（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int PolishingSetTargetTouchTime(int value)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingSetTargetTouchTime(value);
                log?.LogInfo($"PolishingSetTargetTouchTime({value}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 打磨头设置工件质量
         * @param [in] value 工件质量（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int PolishingSetWorkPieceWeight(int value)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.PolishingSetWorkPieceWeight(value);
                log?.LogInfo($"PolishingSetWorkPieceWeight({value}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 设置当前打磨头类型
         * @param [in] polishType 打磨头类型 101-赛威德；102-大儒DFC；103-舒能EFC；104-法奥EFC-200
         * @return 错误码
         */
        public int SetPolishType(int polishType)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetPolishType(polishType);
                log?.LogInfo($"SetPolishType({polishType}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 打磨头设置位置限制
         * @param [in] minPos 最小位置限制（透传，单位由打磨头决定）
         * @param [in] maxPos 最大位置限制（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int SetPolishPosLimit(int minPos, int maxPos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetPolishPosLimit(minPos, maxPos);
                log?.LogInfo($"SetPolishPosLimit({minPos},{maxPos}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 打磨头设置速度限制
         * @param [in] velLmt 速度限制（透传，单位由打磨头决定）
         * @return 错误码
         */
        public int SetPolishVelLimit(int velLmt)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                int rtn = proxy.SetPolishVelLimit(velLmt);
                log?.LogInfo($"SetPolishVelLimit({velLmt}) : {rtn}");
                return rtn;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }

        /**
         * @brief 获取打磨头实时状态反馈
         * @param [out] polishType 当前生效类型 101-赛威德 102-大儒DFC 103-舒能EFC 104-法奥EFC-200
         * @param [out] errorCode 打磨头错误码 0-无错误 其他-打磨头错误码
         * @param [out] actualTorque 当前反馈的打磨力矩（int16，单位由打磨头决定）
         * @param [out] actualPos 当前反馈的打磨位置（double，单位由打磨头决定）
         * @return 错误码
         */
        public int GetPolishingState(ref int polishType, ref int errorCode, ref int actualTorque, ref double actualPos)
        {
            if (IsSockComError())
            {
                return g_sock_com_err;
            }
            try
            {
                object[] result = proxy.GetPolishingState();
                int errcode = (int)result[0];
                if (errcode == 0)
                {
                    polishType = (int)result[1];
                    errorCode = (int)result[2];
                    actualTorque = (int)result[3];
                    actualPos = Convert.ToDouble(result[4]);
                }
                log?.LogInfo($"GetPolishingState(ref {polishType}, ref {errorCode}, ref {actualTorque}, ref {actualPos}) : {errcode}");
                return errcode;
            }
            catch
            {
                if (IsSockComError())
                {
                    log?.LogError("RPC exception");
                    return g_sock_com_err;
                }
                return (int)RobotError.ERR_RPC_ERROR;
            }
        }
    }
}

