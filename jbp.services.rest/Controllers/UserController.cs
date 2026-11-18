using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Web.Http;

using jbp.msg;
using jbp.business.hana;

namespace jbp.services.rest.Controllers
{
    public class UserController : ApiController
    {
        [HttpGet]
        [Route("api/user/GetUserDetails/{userName}")]
        public object GetUserDetails(string userName)
        {
            return UserBusiness.GetUserDetails(userName);
        }

        [HttpGet]
        [Route("api/user/newUserAppMovil/{userMail}")]
        public RespAuthMsg newUserAppMovil(string userMail)
        {
            return UserBusiness.newUserAppMovil(userMail);
        }

        [HttpPost]
        [Route("api/user/login")]
        public RespAuthMsg Login ([FromBody]LoginMsg me)
        {
            return UserBusiness.GetUser(me);
        }
        //[HttpGet]
        //[Route("api/user/getModulosAcceso/{userName}")]
        //public List<string> GetModulosAcceso(string userName)
        //{
        //    return UserBusiness.GetModulosAcceso(userName);
        //}

        [HttpGet]
        [Route("api/user/getDepartamentos")]
        public List<string> getDepartamentos()
        {
            return UserBusiness.getDepartamentos();
        }

        [HttpGet]
        [Route("api/user/getUserAD/{userName}")]
        public object getUserAD(string userName)
        {
            return UserBusiness.getUserAD(userName);
        }

        [HttpPost]
        [Route("api/user/log")]
        public string Log([FromBody] LogMsg me)
        {
            return UserBusiness.Log(me);
        }

        [HttpPost]
        [Route("api/user/testCorreo")]
        public object TestCorreo([FromBody] CorreoMsg me){
            return UserBusiness.TestCorreo(me);
        }

        [HttpGet]
        [Route("api/user/getCodigoImpresoraByUser/{username}")]
        public HttpResponseMessage getCodigoImpresoraByUser(string username){
            if (string.IsNullOrWhiteSpace(username))
                return Request.CreateResponse(HttpStatusCode.BadRequest, new {
                    message = "El nombre de usuario es requerido"
                });

            try{
                string codigo = UserBusiness.getCodigoImpresoraByUser(username);
                if (string.IsNullOrEmpty(codigo))
                    return Request.CreateResponse(HttpStatusCode.NotFound, new {
                        message = $"No existe un código de impresora para el usuario '{username}'"
                    });

                return Request.CreateResponse(HttpStatusCode.OK, new {
                    username = username.Trim(),
                    codigoImpresora = codigo
                });
            }
            catch (Exception error){
                return Request.CreateResponse(HttpStatusCode.InternalServerError, new {
                    message = "Ocurrió un problema al consultar el código de impresora",
                    error = error.Message
                });
            }
        }

        [HttpGet]
        [Route("api/user/getAllCodigoImpresora")]
        public HttpResponseMessage getAllCodigoImpresora(int pageIndex = 0, int pageSize = 10, string search = null){
            try{
                var resp = UserBusiness.getAllCodigoImpresora(pageIndex, pageSize, search);
                return Request.CreateResponse(HttpStatusCode.OK, resp);
            }
            catch (Exception error){
                return Request.CreateResponse(HttpStatusCode.InternalServerError, new {
                    message = "Ocurrió un problema al obtener los datos",
                    error = error.Message
                });
            }
        }

        [HttpPost]
        [Route("api/user/codigoImpresoraInsert")]
        public HttpResponseMessage codigoImpresoraInsert([FromBody] CodigoImpresoraMsg me){
            if (me == null)
                return Request.CreateResponse(HttpStatusCode.BadRequest, new {
                    message = "Los datos de entrada son requeridos"
                });

            try{
                int resp = UserBusiness.codigoImpresoraInsert(me);
                return Request.CreateResponse(HttpStatusCode.OK, new { 
                    message = "Se generó el código para la impresora",
                    resp});
            }
            catch (ArgumentException error){
                return Request.CreateResponse(HttpStatusCode.BadRequest, new {
                    message = error.Message
                });
            }
            catch (InvalidOperationException error){
                return Request.CreateResponse(HttpStatusCode.Conflict, new {
                    message = error.Message
                });
            }
            catch (Exception error){
                return Request.CreateResponse(HttpStatusCode.InternalServerError, new{
                    message = "Ocurrió un problema al generar el código para la impresora",
                    error = error.Message
                });
            }
        }

        [HttpPut]
        [Route("api/user/codigoImpresoraUpdate")]
        public HttpResponseMessage codigoImpresoraUpdate([FromBody] CodigoImpresoraMsg me)
        {
            if (me == null)
                return Request.CreateResponse(HttpStatusCode.BadRequest, new {
                    message = "Los datos de entrada son requeridos"
                });

            try{
                UserBusiness.codigoImpresoraUpdate(me);
                return Request.CreateResponse(HttpStatusCode.OK, new {
                    message = "Se actualizó el tipo de impresora correctamente"
                });
            }
            catch (ArgumentException error){
                return Request.CreateResponse(HttpStatusCode.BadRequest, new {
                    message = error.Message
                });
            }
            catch (KeyNotFoundException error){
                return Request.CreateResponse(HttpStatusCode.NotFound, new {
                    message = error.Message
                });
            }
            catch (Exception error){
                return Request.CreateResponse(HttpStatusCode.InternalServerError, new {
                    message = "Ocurrió un problema al actualizar el tipo de impresora",
                    error = error.Message
                });
            }
        }

        [HttpDelete]
        [Route("api/user/codigoImpresoraDelete/{codigo}")]
        public HttpResponseMessage codigoImpresoraDelete(int codigo)
        {
            try
            {
                UserBusiness.codigoImpresoraDelete(codigo);
                return Request.CreateResponse(HttpStatusCode.OK, new {
                    message = "Se eliminó el registro correctamente"
                });
            }
            catch (ArgumentException error)
            {
                return Request.CreateResponse(HttpStatusCode.BadRequest, new {
                    message = error.Message
                });
            }
            catch (KeyNotFoundException error)
            {
                return Request.CreateResponse(HttpStatusCode.NotFound, new {
                    message = error.Message
                });
            }
            catch (Exception error)
            {
                return Request.CreateResponse(HttpStatusCode.InternalServerError, new {
                    message = "Ocurrió un problema al eliminar el registro",
                    error = error.Message
                });
            }
        }
    }
}