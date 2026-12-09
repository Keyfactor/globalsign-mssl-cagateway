// Copyright 2021 Keyfactor
// Licensed under the Apache License, Version 2.0 (the "License"); you may not use this file except in compliance with the License.
// You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
// Unless required by applicable law or agreed to in writing, software distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied. See the License for the specific language governing permissions
// and limitations under the License.
using CAProxy.AnyGateway.Models;
using CAProxy.Common;

using CSS.Common.Logging;
using CSS.PKI;
using CSS.PKI.X509;

using Keyfactor.Extensions.AnyGateway.GlobalSign.Api;
using Keyfactor.Extensions.AnyGateway.GlobalSign.Services.Order;
using Keyfactor.Extensions.AnyGateway.GlobalSign.Services.Query;

using Org.BouncyCastle.Asn1.Esf;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace Keyfactor.Extensions.AnyGateway.GlobalSign.Client
{
	/// <summary>
	/// GlobalSign rejected a renewal with error -6102 (original order not renewable: wrong CN, not issued,
	/// already renewed or, as handled by the proxy, already reissued).
	/// </summary>
	public class GlobalSignRenewalRejectedException : Exception
	{
		public GlobalSignRenewalRejectedException(string message) : base(message)
		{
		}
	}

	public class GlobalSignApiClient : LoggingClientBase
	{
		private readonly GlobalSignCAConfig Config;
		public GASService QueryService;
		public ManagedSSLService OrderService;

		public GlobalSignApiClient(GlobalSignCAConfig config)
		{
			Config = config;
			QueryService = new GASService() { Url = config.GetUrl(GlobalSignServiceType.QUERY) };
			OrderService = new ManagedSSLService() { Url = config.GetUrl(GlobalSignServiceType.ORDER) };
		}

		public List<OrderDetail> GetCertificatesForSync(bool fullSync, DateTime? lastSync, DateTime startDate, int intervalDays)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			using (this.QueryService)
			{
				if (fullSync)
				{
					if (startDate > new DateTime(2000, 01, 01))
					{
						DateTime finalStop = DateTime.UtcNow;
						List<OrderDetail> certs = new List<OrderDetail>();
						DateTime endDate = startDate.AddDays(intervalDays);
						if (endDate > finalStop)
						{
							endDate = finalStop;
						}
						certs.AddRange(GetCertificatesByDateRange(startDate, endDate));
						while (endDate < finalStop)
						{
							startDate = endDate.AddSeconds(1);
							endDate = startDate.AddDays(intervalDays);
							if (endDate > finalStop)
							{
								endDate = finalStop;
							}
							certs.AddRange(GetCertificatesByDateRange(startDate, endDate));
						}
						return certs;
					}
					else
					{
						throw new Exception("SyncStartDate cannot be before 1/1/2000");
					}
				}
				else //Incremental Sync
				{
					return GetModifiedCertificatesByDateRange(lastSync, DateTime.UtcNow);
				}
			}
		}

		private List<OrderDetail> GetModifiedCertificatesByDateRange(DateTime? fDate, DateTime? tDate)
		{
			var tmpFromDate = fDate ?? DateTime.MinValue;
			var tmpToDate = tDate ?? DateTime.UtcNow;

			QbV1GetModifiedOrdersRequest req = new QbV1GetModifiedOrdersRequest
			{
				QueryRequestHeader = new Services.Query.QueryRequestHeader
				{
					AuthToken = Config.GetQueryAuthToken()
				},
				FromDate = tmpFromDate.ToString(Constants.DATE_FORMAT_STRING, DateTimeFormatInfo.InvariantInfo),
				ToDate = tmpToDate.ToString(Constants.DATE_FORMAT_STRING, DateTimeFormatInfo.InvariantInfo),
				OrderQueryOption = new OrderQueryOption
				{
					ReturnOrderOption = "true",
					ReturnCertificateInfo = "true",
					ReturnFulfillment = "true",
					ReturnOriginalCSR = "true"
				}
			};

			var modOrdersResponse = QueryService.GetModifiedOrders(req);

			if (modOrdersResponse.QueryResponseHeader.SuccessCode == 0)
			{
				var retVal = modOrdersResponse.OrderDetails?.ToList() ?? new List<OrderDetail>();
				Logger.Debug($"Retrieved {retVal.Count} orders from GlobalSign");
				return retVal;
			}
			else
			{
				int errCode = int.Parse(modOrdersResponse.QueryResponseHeader.Errors[0].ErrorCode);
				Logger.Error($"Unable to retrieve certificates:");
				foreach (var e in modOrdersResponse.QueryResponseHeader.Errors)
				{
					Logger.Error($"{e.ErrorCode} | {e.ErrorField} | {e.ErrorMessage}");
				}
				var gsError = GlobalSignErrorIndex.GetGlobalSignError(errCode);
				Logger.Error(gsError.DetailedMessage);
				throw new UnsuccessfulRequestException(gsError.Message, gsError.HResult);
			}
		}

		private List<OrderDetail> GetCertificatesByDateRange(DateTime? fromDate, DateTime? toDate)
		{
			var tmpFromDate = fromDate ?? DateTime.MinValue;
			var tmpToDate = toDate ?? DateTime.UtcNow;

			QbV1GetOrderByDateRangeRequest req = new QbV1GetOrderByDateRangeRequest
			{
				QueryRequestHeader = new Services.Query.QueryRequestHeader
				{
					AuthToken = Config.GetQueryAuthToken()
				},
				FromDate = tmpFromDate.ToString(Constants.DATE_FORMAT_STRING, DateTimeFormatInfo.InvariantInfo),
				ToDate = tmpToDate.ToString(Constants.DATE_FORMAT_STRING, DateTimeFormatInfo.InvariantInfo),
				OrderQueryOption = new OrderQueryOption
				{
					ReturnOrderOption = "true",
					ReturnCertificateInfo = "true",
					ReturnFulfillment = "true",
					ReturnOriginalCSR = "true"
				}
			};
			Logger.Debug($"Retrieving all orders between {tmpFromDate} and {tmpToDate}");
			var allOrdersResponse = QueryService.GetOrderByDateRange(req);

			if (allOrdersResponse.QueryResponseHeader.SuccessCode == 0)
			{
				var retVal = allOrdersResponse.OrderDetails?.ToList() ?? new List<OrderDetail>();
				Logger.Debug($"Retrieved {retVal.Count} orders from GlobalSign");
				return retVal;
			}
			else
			{
				int errCode = int.Parse(allOrdersResponse.QueryResponseHeader.Errors[0].ErrorCode);
				Logger.Error($"Unable to retrieve certificates:");
				foreach (var e in allOrdersResponse.QueryResponseHeader.Errors)
				{
					Logger.Error($"{e.ErrorCode} | {e.ErrorField} | {e.ErrorMessage}");
				}
				var gsError = GlobalSignErrorIndex.GetGlobalSignError(errCode);
				Logger.Error(gsError.DetailedMessage);
				throw new UnsuccessfulRequestException(gsError.Message, gsError.HResult);
			}
		}

		public CAConnectorCertificate GetCertificateById(string caRequestID)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			QbV1GetOrderByOrderIdRequest request = new QbV1GetOrderByOrderIdRequest
			{
				QueryRequestHeader = new Services.Query.QueryRequestHeader
				{
					AuthToken = Config.GetQueryAuthToken()
				},
				OrderID = caRequestID,
				OrderQueryOption = new OrderQueryOption
				{
					// OrderStatus = "true",
					ReturnCertificateInfo = "true",
					ReturnOriginalCSR = "true",
					ReturnFulfillment = "true",
				}
			};

			using (var service = this.QueryService)
			{
				Logger.Debug($"Retrieving details of certificate with request ID {caRequestID}");
				var response = service.GetOrderByOrderID(request);
				if (response.OrderResponseHeader.SuccessCode == 0)
				{
					Logger.Debug($"Certificate with request ID {caRequestID} successfully retrieved");
					GlobalSignOrderStatus orderStatus = (GlobalSignOrderStatus)Enum.Parse(typeof(GlobalSignOrderStatus), response.OrderDetail.CertificateInfo.CertificateStatus);
					DateTime? subDate = DateTime.TryParse(response?.OrderDetail?.OrderInfo?.OrderDate, out DateTime orderDate) ? orderDate : (DateTime?)null;
					DateTime? resDate = DateTime.TryParse(response?.OrderDetail?.OrderInfo?.OrderCompleteDate, out DateTime completeDate) ? completeDate : (DateTime?)null;
					DateTime? revDate = DateTime.TryParse(response?.OrderDetail?.OrderInfo?.OrderDeactivatedDate, out DateTime deactivateDate) ? deactivateDate : (DateTime?)null;
					Logger.MethodExit(ILogExtensions.MethodLogLevel.Debug);
					return new CAConnectorCertificate()
					{
						CARequestID = caRequestID,
						ProductID = response.OrderDetail?.OrderInfo?.ProductCode,
						SubmissionDate = subDate,
						ResolutionDate = resDate,
						Status = OrderStatus.ConvertToKeyfactorStatus(orderStatus),
						CSR = response.OrderDetail?.Fulfillment?.OriginalCSR,
						Certificate = response.OrderDetail?.Fulfillment?.ServerCertificate?.X509Cert,
						RevocationReason = 0,
						RevocationDate = orderStatus == GlobalSignOrderStatus.Revoked ? revDate : new DateTime?()
					};
				}
				else
				{
					int errCode = int.Parse(response.OrderResponseHeader.Errors[0].ErrorCode);
					var gsError = GlobalSignErrorIndex.GetGlobalSignError(errCode);
					Logger.Error(gsError.DetailedMessage);
					throw new UnsuccessfulRequestException(gsError.Message, gsError.HResult);
				}
			}
		}

		public CAConnectorCertificate PickupCertificateById(string caRequestId)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			Logger.Debug($"Attempting to pick up order with order ID {caRequestId}");
			QbV1GetOrderByOrderIdRequest request = new QbV1GetOrderByOrderIdRequest
			{
				QueryRequestHeader = new Services.Query.QueryRequestHeader
				{
					AuthToken = Config.GetQueryAuthToken()
				},
				OrderID = caRequestId,
				OrderQueryOption = new OrderQueryOption
				{
					ReturnCertificateInfo = "true",
					ReturnOriginalCSR = "true",
					ReturnFulfillment = "true"
				}
			};

			using (var service = this.QueryService)
			{
				var response = service.GetOrderByOrderID(request);

				if (response.OrderResponseHeader.SuccessCode == 0)
				{
					Logger.Debug($"Order with order ID {caRequestId} successfully picked up");
					GlobalSignOrderStatus orderStatus = (GlobalSignOrderStatus)Enum.Parse(typeof(GlobalSignOrderStatus), response.OrderDetail.CertificateInfo.CertificateStatus);
					if (orderStatus == GlobalSignOrderStatus.Issued)
					{
						DateTime? orderDate = DateTime.TryParse(response?.OrderDetail?.OrderInfo?.OrderDate, out DateTime orderDateTime) ? orderDateTime : (DateTime?)null;
						DateTime? completeDate = DateTime.TryParse(response?.OrderDetail?.OrderInfo?.OrderCompleteDate, out DateTime orderCompleteDate) ? orderCompleteDate : (DateTime?)null;
						DateTime? deactivateDate = DateTime.TryParse(response?.OrderDetail?.OrderInfo?.OrderDeactivatedDate, out DateTime orderDeactivateDate) ? orderDeactivateDate : (DateTime?)null;
						Logger.MethodExit(ILogExtensions.MethodLogLevel.Debug);
						return new CAConnectorCertificate()
						{
							CARequestID = caRequestId,
							ProductID = response.OrderDetail.OrderInfo.ProductCode,
							SubmissionDate = orderDate,
							ResolutionDate = completeDate,
							Status = OrderStatus.ConvertToKeyfactorStatus(orderStatus),
							CSR = response.OrderDetail.Fulfillment.OriginalCSR,
							Certificate = response.OrderDetail.Fulfillment.ServerCertificate.X509Cert,
							RevocationReason = 0,
							RevocationDate = orderStatus == GlobalSignOrderStatus.Revoked ? deactivateDate : new DateTime?()
						};
					}
				}

				string logMsg = $"Certificate for order {caRequestId} was not immediately available. Once issued, it should be picked up by the next gateway sync.";

				Logger.Info(logMsg);
			}


			var gsError = GlobalSignErrorIndex.GetGlobalSignError(-9916);
			string errorMsg = "Unable to pickup certificate during configured pickup window. Check for required approvals in GlobalSign portal. This can also be caused by a delay with GlobalSign, in which case the certificate will get picked up by a future sync";
			Logger.Error(errorMsg);
			Logger.Error(gsError.DetailedMessage);
			return new CAConnectorCertificate()
			{
				CARequestID = caRequestId,
				Status = 13          //ExternalValidation
			};
		}

		private const int RENEWAL_REJECTED_ERROR_CODE = 6102;
		private const int MAX_REISSUE_HOPS = 25;
		private const int MAX_REISSUE_CANDIDATES = 100;

		/// <summary>
		/// Looks for a reissue of the given order and returns the latest issued order in the reissue chain,
		/// or null if the order has no issued reissue.
		/// GlobalSign only records the child-to-parent link (OrderInfo.OriginalOrderIDForReIssue), so this lists the
		/// orders for the same common name placed since the original and walks the links forward. It is intended for the
		/// rare case where a renewal was rejected (-6102) and should not be called on the normal path.
		/// </summary>
		public string FindLatestReissueOrderId(string orderId)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			OrderDetail original = GetOrderDetailById(orderId);
			string fqdn = original.CertificateInfo?.CommonName;
			if (string.IsNullOrWhiteSpace(fqdn))
			{
				fqdn = original.OrderInfo?.DomainName;
			}
			if (string.IsNullOrWhiteSpace(fqdn))
			{
				Logger.Warn($"Unable to determine the common name of order {orderId}; cannot search for reissues.");
				return null;
			}

			// A reissue can only exist on or after the original's order date.
			DateTime from = ParseGsDate(original.OrderInfo?.OrderDate) ?? DateTime.UtcNow.AddYears(-3);
			DateTime to = DateTime.UtcNow;
			Logger.Debug($"Searching for reissues of order {orderId} (CN {fqdn}) between {from:u} and {to:u}");

			QbV1GetCertificateOrdersRequest request = new QbV1GetCertificateOrdersRequest
			{
				QueryRequestHeader = new Services.Query.QueryRequestHeader
				{
					AuthToken = Config.GetQueryAuthToken()
				},
				FQDN = fqdn,
				FromDate = from.ToString(Constants.DATE_FORMAT_STRING, DateTimeFormatInfo.InvariantInfo),
				ToDate = to.ToString(Constants.DATE_FORMAT_STRING, DateTimeFormatInfo.InvariantInfo)
			};
			var listResponse = QueryService.GetCertificateOrders(request);
			if (listResponse.QueryResponseHeader.SuccessCode != 0)
			{
				string errors = string.Join("; ", (listResponse.QueryResponseHeader.Errors ?? new Services.Query.Error[0])
					.Select(e => $"{e.ErrorCode}|{e.ErrorField}|{e.ErrorMessage}"));
				throw new Exception($"Unable to list GlobalSign orders for {fqdn}: {errors}");
			}

			List<string> candidateIds = (listResponse.SearchOrderDetails ?? new SearchOrderDetail[0])
				.Select(o => o.OrderID)
				.Where(id => !string.IsNullOrWhiteSpace(id) && !string.Equals(id, orderId, StringComparison.OrdinalIgnoreCase))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
			Logger.Debug($"Found {candidateIds.Count} other order(s) for {fqdn} to check");
			if (candidateIds.Count > MAX_REISSUE_CANDIDATES)
			{
				Logger.Warn($"More than {MAX_REISSUE_CANDIDATES} orders found for {fqdn}; only the first {MAX_REISSUE_CANDIDATES} will be checked.");
				candidateIds = candidateIds.Take(MAX_REISSUE_CANDIDATES).ToList();
			}

			// Index the candidates by the order they were reissued from.
			var childrenByParent = new Dictionary<string, List<OrderDetail>>(StringComparer.OrdinalIgnoreCase);
			foreach (string candidateId in candidateIds)
			{
				OrderDetail detail = GetOrderDetailById(candidateId);
				OrderInfo info = detail.OrderInfo;
				Logger.Trace($"Order {candidateId}: OriginalOrderIDForReIssue='{info?.OriginalOrderIDForReIssue}', OriginalOrderIDForRenewal='{info?.OriginalOrderIDForRenewal}', Status='{detail.CertificateInfo?.CertificateStatus}'");

				string parentId = info?.OriginalOrderIDForReIssue;
				if (string.IsNullOrWhiteSpace(parentId))
				{
					continue;
				}

				List<OrderDetail> siblings;
				if (!childrenByParent.TryGetValue(parentId, out siblings))
				{
					siblings = new List<OrderDetail>();
					childrenByParent[parentId] = siblings;
				}
				siblings.Add(detail);
			}

			// Walk forward from the original: A -> B -> C ...
			string currentId = orderId;
			int hops = 0;
			var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { orderId };
			List<OrderDetail> children;
			while (hops < MAX_REISSUE_HOPS && childrenByParent.TryGetValue(currentId, out children))
			{
				// Only an issued order can be a renewal target. Prefer the newest if there are several.
				OrderDetail next = children
					.Where(c => IsIssued(c.CertificateInfo?.CertificateStatus))
					.OrderByDescending(c => ParseGsDate(c.OrderInfo?.OrderDate) ?? DateTime.MinValue)
					.FirstOrDefault();
				string nextId = next?.OrderInfo?.OrderId;
				if (string.IsNullOrWhiteSpace(nextId))
				{
					break;
				}

				if (!visited.Add(nextId))
				{
					Logger.Warn($"Cycle detected in reissue chain at order {nextId}. Stopping.");
					break;
				}

				Logger.Debug($"Order {currentId} was reissued as order {nextId}");
				currentId = nextId;
				hops++;
			}

			Logger.MethodExit(ILogExtensions.MethodLogLevel.Debug);
			return hops == 0 ? null : currentId;
		}

		private OrderDetail GetOrderDetailById(string orderId)
		{
			QbV1GetOrderByOrderIdRequest request = new QbV1GetOrderByOrderIdRequest
			{
				QueryRequestHeader = new Services.Query.QueryRequestHeader
				{
					AuthToken = Config.GetQueryAuthToken()
				},
				OrderID = orderId,
				OrderQueryOption = new OrderQueryOption
				{
					ReturnOrderOption = "true",
					ReturnCertificateInfo = "true"
				}
			};

			var response = QueryService.GetOrderByOrderID(request);
			if (response.OrderResponseHeader.SuccessCode != 0 || response.OrderDetail == null)
			{
				string errors = string.Join("; ", (response.OrderResponseHeader.Errors ?? new Services.Query.Error[0])
					.Select(e => $"{e.ErrorCode}|{e.ErrorField}|{e.ErrorMessage}"));
				throw new Exception($"Unable to retrieve GlobalSign order {orderId}: {errors}");
			}

			return response.OrderDetail;
		}

		private static bool IsIssued(string certificateStatus)
		{
			GlobalSignOrderStatus status;
			return Enum.TryParse(certificateStatus, out status) && status == GlobalSignOrderStatus.Issued;
		}

		private static DateTime? ParseGsDate(string value)
		{
			DateTime parsed;
			return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out parsed)
				? parsed
				: (DateTime?)null;
		}

		public List<DomainDetail> GetDomains()
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			var response = OrderService.GetDomains(new BmV1GetDomainsRequest { QueryRequestHeader = new Services.Order.QueryRequestHeader { AuthToken = Config.GetOrderAuthToken() } });
			if (response.QueryResponseHeader.SuccessCode == 0)
			{
				var retVal = response.DomainDetails?.ToList() ?? new List<DomainDetail>();
				Logger.Debug($"Successfully retrieved {retVal.Count} domains");
				return retVal;
			}

			int errCode = int.Parse(response.QueryResponseHeader.Errors[0].ErrorCode);
			var gsError = GlobalSignErrorIndex.GetGlobalSignError(errCode);
			Logger.Error(gsError.DetailedMessage);
			throw new UnsuccessfulRequestException(gsError.Message, gsError.HResult);
		}

		public List<SearchMsslProfileDetail> GetProfiles()
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			var response = OrderService.GetMSSLProfiles(new BmV1GetMsslProfilesRequest { QueryRequestHeader = new Services.Order.QueryRequestHeader { AuthToken = Config.GetOrderAuthToken() } });
			if (response.QueryResponseHeader.SuccessCode == 0)
			{
				var retVal = response.SearchMSSLProfileDetails.ToList();
				Logger.Debug($"Successfully retrieved {retVal.Count} profiles");
				return retVal;
			}
			int errCode = int.Parse(response.QueryResponseHeader.Errors[0].ErrorCode);
			var gsError = GlobalSignErrorIndex.GetGlobalSignError(errCode);
			Logger.Error(gsError.DetailedMessage);
			throw new UnsuccessfulRequestException(gsError.Message, gsError.HResult);
		}

		public EnrollmentResult Enroll(GlobalSignEnrollRequest enrollRequest)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			using (this.OrderService)
			{
				var rawRequest = enrollRequest.Request;
				Logger.Trace($"Request details:");
				Logger.Trace($"Profile ID: {rawRequest.MSSLProfileID}");
				Logger.Trace($"Domain ID: {rawRequest.MSSLDomainID}");
				Logger.Trace($"Contact Info: {rawRequest.ContactInfo.FirstName}, {rawRequest.ContactInfo.LastName}, {rawRequest.ContactInfo.Email}, {rawRequest.ContactInfo.Phone}");
				Logger.Trace($"SAN Count: {rawRequest.SANEntries.Count()}");
				if (rawRequest.SANEntries.Count() > 0)
				{
					Logger.Trace($"SANs: {string.Join(",", rawRequest.SANEntries.Select(s => s.SubjectAltName))}");
				}
				Logger.Trace($"Product Code: {rawRequest.OrderRequestParameter.ProductCode}");
				Logger.Trace($"Order Kind: {rawRequest.OrderRequestParameter.OrderKind}");
				if (!string.IsNullOrEmpty(rawRequest.OrderRequestParameter.BaseOption))
				{
					Logger.Trace($"Order Base Option: {rawRequest.OrderRequestParameter.BaseOption}");
				}
				var response = OrderService.PVOrder(rawRequest);
				if (response.OrderResponseHeader.SuccessCode == 0)
				{
					Logger.Debug($"Enrollment request successfully submitted");
					var certStatus = (GlobalSignOrderStatus)Enum.Parse(typeof(GlobalSignOrderStatus), response.PVOrderDetail.CertificateInfo.CertificateStatus);

					switch (certStatus)
					{
						case GlobalSignOrderStatus.Issued:
							return new EnrollmentResult
							{
								CARequestID = response.OrderID,
								Certificate = response.PVOrderDetail.Fulfillment.ServerCertificate.X509Cert,
								Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.ISSUED,
							};

						case GlobalSignOrderStatus.PendingApproval:
						case GlobalSignOrderStatus.Waiting:
							return new EnrollmentResult
							{
								CARequestID = response.OrderID,
								Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.EXTERNAL_VALIDATION,
								StatusMessage = $"Enrollment is pending review.  Check GlobalSign Portal for more detail."
							};
					}
				}

				int errorCode = int.Parse(response.OrderResponseHeader.Errors[0].ErrorCode);
				GlobalSignError err = GlobalSignErrorIndex.GetGlobalSignError(errorCode);
				if (errorCode <= -101 && errorCode >= -104) // Invalid parameter errors, provide more information
				{
					err.ErrorDetails = string.Format(err.ErrorDetails, response.OrderResponseHeader.Errors[0].ErrorField);
				}
				foreach (var e in response.OrderResponseHeader.Errors)
				{
					Logger.Error($"{e.ErrorCode}|{e.ErrorField}|{e.ErrorMessage}");
				}
				return new EnrollmentResult
				{
					Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.FAILED,
					StatusMessage = $"Enrollment failed. {err.DetailedMessage}"
				};
			}
		}

		public EnrollmentResult Renew(GlobalSignRenewRequest renewRequest)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			using (this.OrderService)
			{
				var rawRequest = renewRequest.Request;
				Logger.Trace($"Request details:");
				Logger.Trace($"Profile ID: {rawRequest.MSSLProfileID}");
				Logger.Trace($"Domain ID: {rawRequest.MSSLDomainID}");
				Logger.Trace($"Contact Info: {rawRequest.ContactInfo.FirstName}, {rawRequest.ContactInfo.LastName}, {rawRequest.ContactInfo.Email}, {rawRequest.ContactInfo.Phone}");
				Logger.Trace($"SAN Count: {rawRequest.SANEntries.Count()}");
				if (rawRequest.SANEntries.Count() > 0)
				{
					Logger.Trace($"SANs: {string.Join(",", rawRequest.SANEntries.Select(s => s.SubjectAltName))}");
				}
				Logger.Trace($"Product Code: {rawRequest.OrderRequestParameter.ProductCode}");
				Logger.Trace($"Order Kind: {rawRequest.OrderRequestParameter.OrderKind}");
				if (!string.IsNullOrEmpty(rawRequest.OrderRequestParameter.BaseOption))
				{
					Logger.Trace($"Order Base Option: {rawRequest.OrderRequestParameter.BaseOption}");
				}
				Logger.Trace($"Renewal Target: {rawRequest.OrderRequestParameter.RenewalTargetOrderID}");
				var response = OrderService.PVOrder(rawRequest);
				if (response.OrderResponseHeader.SuccessCode == 0)
				{
					Logger.Debug($"Renewal request successfully submitted");
					var certStatus = (GlobalSignOrderStatus)Enum.Parse(typeof(GlobalSignOrderStatus), response.PVOrderDetail.CertificateInfo.CertificateStatus);

					switch (certStatus)
					{
						case GlobalSignOrderStatus.Issued:
							return new EnrollmentResult
							{
								CARequestID = response.OrderID,
								Certificate = response.PVOrderDetail.Fulfillment.ServerCertificate.X509Cert,
								Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.ISSUED,
							};

						case GlobalSignOrderStatus.PendingApproval:
						case GlobalSignOrderStatus.Waiting:
							return new EnrollmentResult
							{
								CARequestID = response.OrderID,
								Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.EXTERNAL_VALIDATION,
								StatusMessage = $"Enrollment is pending review.  Check GlobalSign Portal for more detail."
							};
					}
				}
				int errorCode = int.Parse(response.OrderResponseHeader.Errors[0].ErrorCode);
				GlobalSignError err = GlobalSignErrorIndex.GetGlobalSignError(errorCode);
				if (errorCode <= -101 && errorCode >= -104) // Invalid parameter errors, provide more information
				{
					err.ErrorDetails = string.Format(err.ErrorDetails, response.OrderResponseHeader.Errors[0].ErrorField);
				}
				foreach (var e in response.OrderResponseHeader.Errors)
				{
					Logger.Error($"{e.ErrorCode}|{e.ErrorField}|{e.ErrorMessage}");
				}
				// -6102: GlobalSign refused to renew the target order. One cause is that the order was reissued and
				// the reissued order is the one that must be renewed. Let the caller decide whether to look for it.
				if (Math.Abs(errorCode) == RENEWAL_REJECTED_ERROR_CODE)
				{
					throw new GlobalSignRenewalRejectedException($"Enrollment failed. {err.DetailedMessage}");
				}
				return new EnrollmentResult
				{
					Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.FAILED,
					StatusMessage = $"Enrollment failed. {err.DetailedMessage}"
				};
			}
		}

		public EnrollmentResult Reissue(GlobalSignReissueRequest reissueRequest, string priorSn)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			using (this.QueryService)
			{
				var response = QueryService.ReIssue(reissueRequest.Request);
				if (response.OrderResponseHeader.SuccessCode == 0)
				{
					Logger.Debug($"Reissue request successfully submitted");
					var pickupResponse = PickupCertificateById(response.OrderID);

					if (pickupResponse.Status == 13)
					{
						return new EnrollmentResult
						{
							CARequestID = response.OrderID,
							Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.EXTERNAL_VALIDATION
						};
					}

					var cert = CertificateConverterFactory.FromPEM(pickupResponse.Certificate).ToX509Certificate2();

					if (pickupResponse.Status == 20 || (cert.SerialNumber != priorSn))
					{
						return new EnrollmentResult
						{
							CARequestID = response.OrderID,
							Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.ISSUED,
							Certificate = pickupResponse.Certificate
						};
					}
				}

				GlobalSignError err = GlobalSignErrorIndex.GetGlobalSignError(int.Parse(response.OrderResponseHeader.Errors[0].ErrorCode));
				foreach (var e in response.OrderResponseHeader.Errors)
				{
					Logger.Error($"{e.ErrorCode}|{e.ErrorField}|{e.ErrorMessage}");
				}
				return new EnrollmentResult
				{
					Status = (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.FAILED,
					StatusMessage = $"Enrollment failed. {err.DetailedMessage}"
				};
			}
		}

		public int RevokeCertificateById(string caRequestId)
		{
			Logger.MethodEntry(ILogExtensions.MethodLogLevel.Debug);
			using (this.OrderService)
			{
				BmV1ModifyMsslOrderRequest request = new BmV1ModifyMsslOrderRequest
				{
					OrderRequestHeader = new Services.Order.OrderRequestHeader { AuthToken = Config.GetOrderAuthToken() },
					OrderID = caRequestId,
					ModifyOrderOperation = "Revoke"
				};
				Logger.Debug($"Attempting to revoke certificate with request ID {caRequestId}");
				var response = OrderService.ModifyMSSLOrder(request);
				if (response.OrderResponseHeader.SuccessCode == 0)
				{
					Logger.Debug($"Certificate with request ID {caRequestId} successfully revoked");
					return (int)CSS.PKI.PKIConstants.Microsoft.RequestDisposition.REVOKED;
				}

				int errCode = int.Parse(response.OrderResponseHeader.Errors[0].ErrorCode);
				foreach (var e in response.OrderResponseHeader.Errors)
				{
					Logger.Error($"{e.ErrorCode}|{e.ErrorField}|{e.ErrorMessage}");
				}
				var gsError = GlobalSignErrorIndex.GetGlobalSignError(errCode);
				Logger.Error(gsError.DetailedMessage);
				throw new UnsuccessfulRequestException(gsError.Message, gsError.HResult);
			}
		}
	}
}