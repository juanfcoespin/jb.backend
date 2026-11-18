using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using jbp.msg;
using System.Runtime.InteropServices;
using TechTools.Exceptions;
using System.DirectoryServices.AccountManagement;
using System.DirectoryServices;
using TechTools.Core.Hana;
using System.Data;
using System.Threading;
using System.Security.Cryptography;



namespace jbp.business.hana
{
    public class UserBusiness
    {
        // para autenticarse con active directory
        [DllImport("advapi32.dll")]
        public static extern bool LogonUser(string name, string domain, string pss, int logType, int logpv, ref IntPtr pht);


        public static bool LogOnAD(string user, string pwd)
        {
            var th = IntPtr.Zero;
            return LogonUser(user, GetDomainName(), pwd, 2, 0, ref th);
        }

        public static RespAuthMsg newUserAppMovil(string userMail)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Extrae el nombre del dominio del equipo
        /// </summary>
        /// <param name="connectedServer">Ej svr1.jbp.com.ec</param>
        /// <returns>jbp.com.ec</returns>
        private static string GetDomainName()
        {
            var domain = new PrincipalContext(ContextType.Domain);
            var ms = string.Empty;
            var connectedServer = domain.ConnectedServer;
            var vect = connectedServer.Split(new char[] { '.' });
            var hostName = vect[0] + ".";
            ms = connectedServer.Replace(hostName, null);
            return ms;
        }

        public static object GetUserDetails(string userName)
        {
            using (PrincipalContext context = new PrincipalContext(ContextType.Domain))
            {
                UserPrincipal user = UserPrincipal.FindByIdentity(context, IdentityType.SamAccountName, userName);
                if (user != null)
                {
                    return new {
                        userDisplayName = user.DisplayName,
                        userMail = user.EmailAddress
                    };
                }
                return null;
            }
        }


        public static RespAuthMsg GetUser(LoginMsg me){
            var ms = new RespAuthMsg();
            try{
                if (LogOnAD(me.User,me.Pwd)) {
                    var domain = new PrincipalContext(ContextType.Domain);
                    var user = UserPrincipal.FindByIdentity(domain, me.User);
                    ms.UserName = me.User;
                    ms.Nombre = user.DisplayName ?? user.Name;
                    ms.correo= user.EmailAddress;
                    
                    foreach (var group in user.GetGroups()) {
                        ms.GruposDirectorioActivo.Add(group.Name);
                    }
                    //ms.Perfiles = GetPerfilesByUserName(me.User);
                    ms.ModulosAcceso = GetModulosAcceso(ms);
                    ms.IdVendor = GetIdVendorByUserName(me.User);
                    ms.codigoImpresora = getCodigoImpresoraByUser(me.User);
                    LogLogin(ms, me.AppName);
                }
            }
            catch (Exception e){
                e=ExceptionManager.GetDeepErrorMessage(e, ExceptionManager.eCapa.Business);
                ms.Error = e.Message;
            }
            return ms;
        }

        public static string getCodigoImpresoraByUser(string username){
            if (string.IsNullOrWhiteSpace(username))
                return null;

            string sql = "SELECT CODIGO FROM CODIGOS_IMPRESORAS WHERE UPPER(USERNAME) = UPPER(?)";
            return new BaseCore().GetScalarByQuery(sql, new Dictionary<string, object> { { "@0", username.Trim() } });
        }

        public static object getAllCodigoImpresora(int pageIndex = 0, int pageSize = 10, string search = null){
            if (pageIndex < 0) pageIndex = 0;
            if (pageSize <= 0) pageSize = 10;
            if (pageSize > 100) pageSize = 100;

            int offset = pageIndex * pageSize;
            var bc = new BaseCore();

            string where = "";
            var countParams = new Dictionary<string, object>();
            var dataParams = new Dictionary<string, object>();

            if (!string.IsNullOrWhiteSpace(search)){
                where = " WHERE UPPER(USERNAME) LIKE UPPER(?) ";
                string like = $"%{search.Trim()}%";
                countParams.Add("@0", like);

                dataParams.Add("@0", like);
                dataParams.Add("@1", pageSize);
                dataParams.Add("@2", offset);
            }
            else{
                dataParams.Add("@0", pageSize);
                dataParams.Add("@1", offset);
            }

            string sqlCount = $"SELECT COUNT(*) FROM CODIGOS_IMPRESORAS {where}";
            int total = bc.GetIntScalarByQuery(sqlCount, countParams.Count > 0 ? countParams : null);

            string sql = $@"SELECT CODIGO, USERNAME, TIPO_IMPRESORA
                            FROM CODIGOS_IMPRESORAS
                            {where}
                            ORDER BY CODIGO ASC
                            LIMIT ? OFFSET ?";
            DataTable data = bc.GetDataTableByQuery(sql, dataParams);

            return new{
                total,
                pageIndex,
                pageSize,
                data
            };
        }

        public static int codigoImpresoraInsert(CodigoImpresoraMsg me){
            if (me == null || string.IsNullOrWhiteSpace(me.Username))
                throw new ArgumentException("El nombre de usuario es requerido.");

            string username = me.Username.Trim();
            var bc = new BaseCore();
            try{
                bc.BeginTransaction();

                string sqlExiste = "SELECT COUNT(*) FROM CODIGOS_IMPRESORAS WHERE UPPER(USERNAME) = UPPER(?)";
                int existe = bc.GetIntScalarTransaction(sqlExiste, new Dictionary<string, object> {
                    { "@0", username }
                });
                if (existe > 0)
                    throw new InvalidOperationException($"El usuario '{username}' ya tiene un código de impresora asignado.");

                string sqlCodigosExistentes = "SELECT CODIGO FROM CODIGOS_IMPRESORAS WHERE CODIGO BETWEEN 1000 AND 9999";
                DataTable dtExistentes = bc.GetDataTableTransaction(sqlCodigosExistentes, null);
                var existentes = new HashSet<int>();
                if (dtExistentes != null)
                {
                    foreach (DataRow row in dtExistentes.Rows)
                    {
                        if (row["CODIGO"] != DBNull.Value && int.TryParse(row["CODIGO"].ToString(), out int cod))
                        {
                            existentes.Add(cod);
                        }
                    }
                }

                int codigoGenerado = GenerarCodigoImpresoraUnico(existentes);

                string sql = @"INSERT INTO CODIGOS_IMPRESORAS(CODIGO, USERNAME, TIPO_IMPRESORA)
                               VALUES (?, ?, ?)";

                bc.ExecuteQueryTransaction(sql, new Dictionary<string, object> {
                    { "@0", codigoGenerado },
                    { "@1", username },
                    { "@2", (object)me.Impresora ?? DBNull.Value }
                });

                bc.Commit();
                return codigoGenerado;
            }
            catch{
                bc.Rollback();
                throw;
            }
        }

        private static int GenerarCodigoImpresoraUnico(HashSet<int> existentes)
        {
            const int minCodigo = 1000;
            const int maxCodigoExclusive = 10000;
            const int totalPosibles = maxCodigoExclusive - minCodigo;

            if (existentes.Count >= totalPosibles)
                throw new InvalidOperationException("No existen códigos de 4 dígitos disponibles.");

            using (var rng = RandomNumberGenerator.Create())
            {
                if (existentes.Count < totalPosibles / 2)
                {
                    while (true)
                    {
                        int candidato = GenerarNumeroAleatorioSeguro(rng, minCodigo, maxCodigoExclusive);
                        if (!existentes.Contains(candidato))
                            return candidato;
                    }
                }

                var disponibles = new List<int>(totalPosibles - existentes.Count);
                for (int i = minCodigo; i < maxCodigoExclusive; i++)
                {
                    if (!existentes.Contains(i))
                        disponibles.Add(i);
                }

                return disponibles[GenerarNumeroAleatorioSeguro(rng, 0, disponibles.Count)];
            }
        }

        private static int GenerarNumeroAleatorioSeguro(RandomNumberGenerator rng, int minInclusive, int maxExclusive)
        {
            uint range = (uint)(maxExclusive - minInclusive);
            uint limit = uint.MaxValue - (uint.MaxValue % range);
            byte[] bytes = new byte[4];
            uint value;
            do
            {
                rng.GetBytes(bytes);
                value = BitConverter.ToUInt32(bytes, 0);
            } while (value >= limit);

            return minInclusive + (int)(value % range);
        }

        public static void codigoImpresoraUpdate(CodigoImpresoraMsg me)
        {
            if (me == null || string.IsNullOrWhiteSpace(me.Username))
                throw new ArgumentException("El nombre de usuario es requerido.");

            string username = me.Username.Trim();
            var bc = new BaseCore();
            try
            {
                bc.BeginTransaction();

                string sql = @"UPDATE CODIGOS_IMPRESORAS
                               SET TIPO_IMPRESORA = ?
                               WHERE UPPER(USERNAME) = UPPER(?)";
                int rowsAffected = bc.ExecuteNonQueryTransaction(sql, new Dictionary<string, object> {
                    { "@0", (object)me.Impresora ?? DBNull.Value },
                    { "@1", username }
                });
                if (rowsAffected == 0)
                    throw new KeyNotFoundException($"No existe un registro de impresora para el usuario '{username}'.");

                bc.Commit();
            }
            catch
            {
                bc.Rollback();
                throw;
            }
        }

        public static void codigoImpresoraDelete(int codigo){
            if (codigo <= 0)
                throw new ArgumentException("El código es inválido.");

            var bc = new BaseCore();
            try
            {
                bc.BeginTransaction();

                string sql = "DELETE FROM CODIGOS_IMPRESORAS WHERE CODIGO = ?";
                int rowsAffected = bc.ExecuteNonQueryTransaction(sql, new Dictionary<string, object> {
                    { "@0", codigo }
                });
                if (rowsAffected == 0)
                    throw new KeyNotFoundException($"No existe un registro con el código '{codigo}'.");

                bc.Commit();
            }
            catch
            {
                bc.Rollback();
                throw;
            }
        }

        private static void LogLogin(RespAuthMsg me, string AppName)
        {
            var logMe = new LogMsg
            {
                UserName = me.Nombre,
                AppName = AppName,
                Obs = "Login"
            };
            Log(logMe);
        }
        public static string Log(LogMsg me)
        {
            try
            {
                var sql = string.Format(@"
                insert into JB_LOG(USER, APP_NAME, FECHA, OBS)
                VALUES(?, ?, CURRENT_TIMESTAMP, ?)
                ");
                new BaseCore().Execute(sql, new Dictionary<string, object> {
                    {"@0", me.UserName }, {"@1",me.AppName }, {"@2",me.Obs }
                });
                return "ok";
            }
            catch(Exception e) {
                return e.Message;
            }
        }

        public static List<string> getDepartamentos()
        {
            var ms = new List<string>();
            try
            {
                // Primero buscamos dinámicamente la carpeta (OU) principal llamada "Departamentos"
                using (var entry = new System.DirectoryServices.DirectoryEntry())
                {
                    using (var searcher = new System.DirectoryServices.DirectorySearcher(entry))
                    {
                        searcher.Filter = "(&(objectCategory=organizationalUnit)(name=Departamentos))";
                        var deptoResult = searcher.FindOne();

                        if (deptoResult != null)
                        {
                            // Obtenemos todos los sub-departamentos (OUs hijos) de esa carpeta
                            using (var childSearcher = new System.DirectoryServices.DirectorySearcher(deptoResult.GetDirectoryEntry()))
                            {
                                childSearcher.Filter = "(objectCategory=organizationalUnit)";
                                childSearcher.SearchScope = System.DirectoryServices.SearchScope.OneLevel;
                                childSearcher.PropertiesToLoad.Add("name");

                                using (var results = childSearcher.FindAll())
                                {
                                    foreach (System.DirectoryServices.SearchResult res in results)
                                    {
                                        if (res.Properties.Contains("name"))
                                        {
                                            ms.Add(res.Properties["name"][0].ToString());
                                        }
                                    }
                                }
                            }
                        }
                        ms.Sort();
                    }
                }
            }
            catch (Exception) { }

            return ms;
        }

        public static ModulosAccesoMS GetModulosAcceso(RespAuthMsg me) {
            var ms = new ModulosAccesoMS();
            // Por grupo de AD
            if (me.GruposDirectorioActivo!=null)
            {
                me.GruposDirectorioActivo.ForEach(grupo => {
                    if (grupo.ToLower() == "ventas"){
                        ms.Ventas = true;
                    }
                    if (grupo.ToLower() == "dashboards")
                    {
                        ms.Dashboards = true;
                    }
                    if (grupo.ToLower() == "bodega"){
                        ms.Bodega = true;
                    }
                    if (grupo.ToLower() == "controlcalidad")
                    {
                        ms.ControlCalidad = true;
                    }
                    if (grupo.ToLower() == "asuntosregulatorios")
                    {
                        ms.FarmacoVigilancia = true;
                    }
                    if (grupo.ToLower() == "visitadoresmedicos")
                    {
                        ms.VisitadoresMedicosFarmacias = true;
                    }
                    if (grupo.ToLower() == "tics")
                    {
                        ms.tics = true;
                    }
                });
            }
            return ms;
        }
        private static int GetIdVendorByUserName(string userName)
        {
            var ms = 0;
            var email = string.Format("{0}@jbp.com.ec", userName);
            var sql = string.Format(@"
                select ""CodVendedor""
                from ""JbpVw_Vendedores""
                where ""Email"" = ?
            ");
            ms = new BaseCore().GetIntScalarByQuery(sql, new Dictionary<string, object> { { "@0", email } });
            return ms;
        }

        public static object TestCorreo(CorreoMsg me)
        {
            string error = null;
            var resp=TechTools.Net.MailUtils.Send(me.to, me.subject, me.body, ref error);
            if (!string.IsNullOrEmpty(error)) {
                return new
                {
                    Error = error
                };
            }
            return true;
        }
        public static object getUserAD(string userName) {
            var dict = new Dictionary<string, string>();
            try
            {
                using (var domain = new PrincipalContext(ContextType.Domain))
                {
                    using (var user = UserPrincipal.FindByIdentity(domain, userName))
                    {
                        if (user != null)
                        {
                            var directoryEntry = user.GetUnderlyingObject() as System.DirectoryServices.DirectoryEntry;
                            if (directoryEntry != null)
                                foreach (string propertyName in directoryEntry.Properties.PropertyNames)
                                {
                                    var val = directoryEntry.Properties[propertyName].Value;
                                    var valStr = val is Array arr ? string.Join(", ", Enumerable.Cast<object>(arr)) : val?.ToString();
                                    dict.Add(propertyName, valStr);
                                }
                        }
                    }
                }
            }
            catch (Exception) { }
            
            return dict;
        }
    }
}
